using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Dnex.Models;
using Dnex.Services.Tools;

namespace Dnex.Services;

public enum DiagLevel { Ok, Info, Warn, Bad }

/// <summary>Строка отчета: итог одной проверки и пояснение.</summary>
/// <summary>
/// Пункт диагностики. Action — что CHIMERION может исправить сама по кнопке (ActionText): «connect», «reconnect», «switch»,
/// «update», «tools», «tool:id» (запустить инструмент), «hosts», «open:адрес» (открыть настройки Windows).
/// </summary>
/// <param name="More">Подробности, которые окно показывает по «Подробнее», а отчет целиком.</param>
/// <param name="Group">Раздел окна: «Подключение», «Нейросети», «Аккаунты и адрес выхода», «Система», «Программы», «Обновления».</param>
public sealed record DiagItem(DiagLevel Level, string Title, string Detail = "", string? Action = null, string? ActionText = null, string More = "", string Group = "");

public sealed record DiagReport(IReadOnlyList<DiagItem> Items, string? PublicIp, DateTime Taken);

/// <summary>
/// Диагностика одним отчетом: версия и права, подключение, доступ к сервисам и страна выхода, помехи в системе,
/// Telegram-прокси и zapret, обновления. Отчет можно скопировать или отправить на GitHub: перед этим из него
/// убираются внешний IP пользователя, локальные адреса, имя пользователя Windows и почта.
/// </summary>
public static class Diagnostics
{
    public const string IssuesUrl = "https://github.com/under2ker/chimerion/issues/new";

    public static async Task<DiagReport> RunAsync(AppSettings st, IReadOnlyList<Tool> tools, CancellationToken ct = default)
    {
        var items = new List<DiagItem>();
        // Раздел каждой строки для окна: метка ставится перед группой, в конце строки получают свой раздел
        var marks = new List<(int At, string Group)>();
        void Mark(string group) => marks.Add((items.Count, group));
        Mark("Подключение");
        var admin = DnsSwitcher.IsAdmin();
        items.Add(new DiagItem(DiagLevel.Info, $"CHIMERION {UpdateChecker.CurrentVersion}",
            $"Windows {Environment.OSVersion.Version}, права администратора: {(admin ? "да" : "нет")}, автозапуск: {(AutoStart.IsEnabled() ? "включен" : "выключен")}"));

        if (DnsSwitcher.LanguageModeWarning(await DnsSwitcher.LanguageModeAsync()) is { } psWarn)
            items.Add(new DiagItem(DiagLevel.Bad, "PowerShell ограничен политикой", psWarn));

        if (st.SplitDns.Enabled && SplitDns.PolicyWarning(SplitDns.PolicyRuleCount()) is { } gpoWarn)
            items.Add(new DiagItem(DiagLevel.Bad, "«Два DNS» не действуют из-за групповой политики", gpoWarn));

        // Подключение и то, что реально стоит на адаптерах
        var active = DnsSwitcher.GetActive();
        var known = System.IO.File.Exists(Storage.PathOf("servers.json")) ? Storage.LoadOrCreate("servers.json", () => new List<Models.DnsServer>()) : new List<Models.DnsServer>();
        var activeServer = active == null ? null : known.FirstOrDefault(x => x.Id == active.ServerId);
        // То же имя, что на главной и в журнале («Россия, Москва»), а не технический источник вроде raw.githubusercontent.com
        var activeName = activeServer?.ShortName ?? active?.Name;
        var current = await DnsSwitcher.GetCurrentAddressesAsync();
        foreach (var issue in (await Task.Run(() => StartupCheck.Inspect(StartupCheck.Current(tools)))).Where(i => i != StartupIssue.StaleBackup))
            items.Add(StartupCheck.NeedsRestore(issue)
                ? new DiagItem(DiagLevel.Bad, StartupCheck.Describe(issue),
                    issue == StartupIssue.DnsNotRestored ? "Копия сохранена. Подключите адаптер и повторите восстановление." : "Прошлое изменение сети оборвалось. Кнопка вернет исходные настройки", "restore-network", "Вернуть настройки")
                : new DiagItem(DiagLevel.Warn, StartupCheck.Describe(issue)));
        if (active == null)
            items.Add(new DiagItem(DiagLevel.Info, "Не подключено", "DNS системы: " + (current.Count == 0 ? "автоматически" : string.Join(", ", current)),
                "connect", "Подключить лучший"));
        else
        {
            var adapters = await DnsSwitcher.GetCurrentAdapterAddressesAsync();
            var onAdapters = !active.Pending && !ConnectionMonitor.NeedsRestore(active, current, !active.UsesNrpt || SplitDns.RulesPresent(), out _, adapters);
            items.Add(new DiagItem(onAdapters ? DiagLevel.Ok : DiagLevel.Bad, !onAdapters ? "Подключение не подтверждено" : $"Подключено: {activeName} с {active.Since:dd.MM HH:mm}",
                !onAdapters ? $"DNS системы не совпадает с подключением ({string.Join(", ", current)}) или не подтверждены правила для ИИ"
                : active.Split ? $"Два DNS: домены ИИ через {activeName} ({string.Join(", ", active.Addresses)}), остальное через «{active.GeneralName}» ({(current.Count == 0 ? "автоматически" : string.Join(", ", current))})"
                : $"DNS системы: {string.Join(", ", current)}" + (active.ReadDohTemplate() != null || active.ProxyListen != null ? ", DoH" : ""),
                onAdapters ? null : "reconnect", "Переподключить"));
            if (active.Split && SplitDns.GeneralIsSmart(st.SplitDns, active.Addresses))
                items.Add(new DiagItem(DiagLevel.Warn, "Общий DNS совпадает со Smart DNS", SplitDns.GeneralIsSmartWarning, "split", "Открыть «Два DNS»"));
            if (active.ProxyListen is { } proxyListen)
                items.Add(DohLocalProxy.IsRunning(proxyListen)
                    ? new DiagItem(DiagLevel.Ok, $"DoH-прокси программы: {proxyListen}", "В этой Windows нет своего DoH, шифрует CHIMERION. Пока она закрыта, DNS идет через прежний DNS сети")
                    : new DiagItem(DiagLevel.Bad, "DoH-прокси программы не работает", "Запросы идут через прежний DNS сети. Переподключитесь к серверу"));
            else if (active.RelayChannel != null)
                items.Add(new DiagItem(DiagLevel.Warn, "Подключение через прежний посредник DoH", "Он заменен прокси внутри программы. Переподключитесь к серверу"));
            items.Add(active.BackupName != null
                ? new DiagItem(DiagLevel.Ok, $"Запасной сервер: {active.BackupName}", $"{string.Join(", ", active.BackupAddresses)}. Если основной перестанет отвечать, Windows перейдет на него сама")
                : new DiagItem(DiagLevel.Info, "Запасного сервера нет", st.UseBackupServer
                    ? "При подключении не нашлось второго рабочего сервера с обычным IPv4-адресом. Проверьте серверы и переподключитесь"
                    : "Выключено в настройках: «Сторож и трей», «Запасной сервер»"));
        }

        // Сервисы: доступ, через что идут и откуда их видит сервис
        var snap = await ConnectionProbe.TakeAsync(st, ct, leakTest: active != null);
        bool noDns = snap.Services.Count > 0 && snap.Services.All(x => x.ResolvedIp is "не резолвится" or "—" or "");
        // Без подключения в Windows может стоять Smart DNS, выставленный вручную (например, Xbox DNS). Если он не дает
        // адреса ИИ, программа об этом должна сказать прямо, а не писать «напрямую не резолвится»
        if (active == null && current.Count > 0 && ManualServer(current) is { } manual)
            items.Add(noDns
                ? new DiagItem(DiagLevel.Bad, $"В Windows вручную стоит {manual}, и он не дает адреса ИИ",
                    "Сервер перестал работать или просит привязать IP на своем сайте. Подключите рабочий сервер кнопкой ниже", "connect", "Подключить лучший")
                : new DiagItem(DiagLevel.Info, $"В Windows вручную стоит {manual}",
                    "CHIMERION им не управляет: сторож и запасной сервер не работают. Лучше подключиться через программу", "connect", "Подключить лучший"));
        Mark("Нейросети");
        foreach (var s in snap.Services)
        {
            var ok = s.Access.StartsWith('✓');
            var where = s.Egress is { } e ? $", видит вас из страны {GeoLocation.CountryName(e.Country)}" : "";
            var closedEgress = s.Egress is { } e2 && EgressWatch.Closed.Contains(e2.Country);
            var route = s.ResolvedIp is "не резолвится" or "—" or "" ? "DNS не дал адрес"
                      : s.Proxied ? $"через Smart DNS {s.ResolvedIp}" : $"напрямую {s.ResolvedIp}";
            var bad = !(ok && !closedEgress);
            var access = s.Access.TrimStart('✓', '✗', ' ');
            // Предположение («закрыт для региона или капча») не выдаем за установленную причину
            var unsure = s.Note != null && s.Note.Contains(" или ");
            // API и сайт проверяются отдельно: «API ответил, сайт не подтвержден» не то же самое, что «закрыт»
            bool apiOnly = bad && s.Note != null && s.Note.Contains("API отвечает", StringComparison.OrdinalIgnoreCase);
            var title = !bad ? $"{s.Name}: открывается" : apiOnly ? $"{s.Name}: сайт не подтвержден" : $"{s.Name}: не открывается";
            var detail = !bad ? route + where
                : apiOnly ? "API ответил, открытие сайта подтвердить не удалось." + (unsure ? " Причина не установлена" : "")
                : $"Итог проверки: {access}." + (unsure || s.Note == null ? " Причина не установлена" : "");
            var more = bad
                ? $"Маршрут: {route}{where}." + (s.Note != null ? $" Проверка: {s.Note}." : "") +
                  (active != null ? " Другой сервер поможет, если сервис закрыт для страны выхода текущего. Если у нового сервера другая страна выхода, программа спросит подтверждение" : "")
                : s.Note ?? "";
            items.Add(new DiagItem(bad ? DiagLevel.Bad : DiagLevel.Ok, title, detail, bad && active != null ? "switch" : null, "Подобрать другой сервер", more));
        }
        Mark("Аккаунты и адрес выхода");
        // Репутация адресов выхода: только адреса прокси сервера, свой IP пользователя не проверяется
        if (active != null)
            foreach (var exitIp in snap.Services.Where(x => x.Proxied && x.Egress != null).Select(x => x.Egress!.Ip).Distinct())
                if (await IpReputation.CheckAsync(exitIp, st.ReferenceDoh, ct) is { } rep)
                {
                    // Две разные проверки одного адреса под одним заголовком: черные списки и оценка риска,
                    // чтобы зеленое «в списках нет» и высокий риск не выглядели противоречием в разных местах окна
                    bool listed = rep.Lists.Length > 0, risky = rep.Risk is >= 66;
                    var lists = listed ? $"Черные списки: есть ({string.Join(", ", rep.Lists)})" : "Черные списки: нет";
                    var risk = rep.Risk is { } r ? $"Оценка риска: {r} из 100" + (string.IsNullOrEmpty(rep.Type) ? "" : $", распознается как {rep.Type}") : "Оценка риска: нет данных";
                    items.Add(new DiagItem(listed || risky ? DiagLevel.Warn : DiagLevel.Ok, $"Адрес выхода {exitIp}", $"{lists}. {risk}",
                        listed || risky ? "switch" : null, "Подобрать сервер в той же стране",
                        "Черные списки DroneBL, UCEPROTECT и SpamCop: с адресов из них входы блокируют чаще. Оценка proxycheck.io: чем выше, тем чаще " +
                        "сервисы считают адрес прокси или VPN и строже проверяют вход. " +
                        (listed || risky ? "Если просят капчу или подтверждение входа, лучше другой адрес в той же стране выхода: смена страны повышает риск блокировки сильнее, " +
                                           "поэтому подбор берет серверы с привычной страной, а на другую страну программа спросит согласие"
                                         : "Делать ничего не нужно")));
                }
        if (AccountSafety.Pinned is { } pin)
            items.Add(new DiagItem(DiagLevel.Info, $"Выбрана страна выхода: {GeoLocation.CountryName(pin)}",
                "Программа подключает и подбирает замену только с выходом в этой стране. Меняется в настройках, во вкладке «Сторож и трей»"));
        // Защита аккаунтов: из каких стран сервисы видели вас за последние 30 дней
        if (st.AccountSafetyGuard)
        {
            var safety = AccountSafety.Load();
            var mism = safety.Compare(snap.Services.Where(x => x.Egress != null).Select(x => new KeyValuePair<string, string?>(x.Name, x.Egress!.Country)));
            var many = snap.Services.Select(x => x.Name).Where(n => safety.CountryCount(n) > AccountSafety.ManyCountries).ToList();
            var homes = snap.Services.Select(x => (x.Name, Home: safety.Home(x.Name))).Where(x => x.Home != null)
                                     .Select(x => $"{x.Name}: {GeoLocation.CountryName(x.Home!)} (стран за 30 дней: {safety.CountryCount(x.Name)})").ToList();
            if (homes.Count == 0)
                items.Add(new DiagItem(DiagLevel.Info, "Защита аккаунтов: истории пока нет", "Программа запоминает, из какой страны сервисы видят вас, и предупредит, если страна начнет меняться"));
            else if (mism.Count > 0 || many.Count > 0)
                items.Add(new DiagItem(DiagLevel.Warn,
                    mism.Count > 0 ? $"Защита аккаунтов: {string.Join(", ", mism.Select(m => m.Service).Distinct())} видят вас не из привычной страны" : $"Защита аккаунтов: много стран у {string.Join(", ", many)}",
                    (mism.Count > 0 ? string.Join("; ", mism.Select(m => $"{m.Service}: обычно {GeoLocation.CountryName(m.Home)}, сейчас {GeoLocation.CountryName(m.Now)}")) + ". " : "") +
                    "Частая смена страны входа повышает риск блокировки аккаунта. Лучше сервер с привычной страной выхода",
                    active != null ? "switch" : null, "Подобрать сервер с привычной страной",
                    (mism.Count > 0 ? $"Сейчас: {AccountSafety.Describe(mism)}. " : "") +
                    (many.Count > 0 ? $"Больше {AccountSafety.ManyCountries} стран за 30 дней: {string.Join(", ", many)}. " : "") +
                    "Обычно: " + string.Join("; ", homes)));
            else
                items.Add(new DiagItem(DiagLevel.Ok, "Защита аккаунтов: страна входа постоянная", string.Join("; ", homes)));
        }

        Mark("Система");
        // Общая карта серверов: что работает у пользователей той же сети провайдера
        if (Crowd.LoadStats() is { } crowd && crowd.Provider.Count > 0 && System.IO.File.Exists(Storage.PathOf("servers.json")))
        {
            items.Add(Crowd.BestForProvider(crowd, known) is { } best
                ? new DiagItem(DiagLevel.Info, $"По данным общей карты у вашего провайдера чаще всего работает {best.Server.ShortName}",
                    $"{best.Rate}% удачных проверок из {best.Total} за сутки у пользователей CHIMERION в той же сети. Это подсказка, а не гарантия")
                : new DiagItem(DiagLevel.Info, "Общая карта: по вашему провайдеру пока мало данных"));
        }

        // WSL для разработчиков: без DNS-туннеля запросы из Linux идут мимо правил «Двух DNS»
        var wsl = DevTools.Check();
        if (wsl.State != DevTools.WslState.None)
        {
            bool bad = wsl.State != DevTools.WslState.Ok;
            items.Add(new DiagItem(!bad ? DiagLevel.Ok : st.SplitDns.Enabled ? DiagLevel.Warn : DiagLevel.Info,
                bad ? "WSL: запросы идут мимо «Двух DNS»" : "WSL: DNS-туннель включен",
                DevTools.Describe(wsl) + (bad && !st.SplitDns.Enabled ? ". Сейчас «Два DNS» выключены, и это не мешает" : ""),
                bad ? "wsl-tunnel" : null, "Включить DNS-туннель"));
        }

        if (snap.Resolvers.Count > 0)
            items.Add(new DiagItem(DiagLevel.Info, "Проверка утечки DNS: через какие серверы на самом деле идут запросы",
                "Тестовый сервер видит, какие DNS к нему обратились. Если нейросети открываются, делать ничего не нужно",
                More: "Обратились: " + string.Join("; ", snap.Resolvers.Select(r => $"{r.Org} ({r.Place.Split(',')[^1].Trim()})").Distinct())));

        // Помехи в системе: VPN, безопасный DNS в браузере, прокси, hosts, IPv6
        var issues = SystemCheck.Run(active?.OnAdapters ?? new List<string>());
        if (tools.OfType<ZapretTool>().Any(z => z.IsInstalled) && ZapretTool.Conflict() is { } zc)
            issues.Add(new SystemCheck.Issue("две копии zapret", zc, "tools", "Открыть обход"));
        if (issues.Count == 0) items.Add(new DiagItem(DiagLevel.Ok, "Помех в системе не найдено"));
        foreach (var i in issues) items.Add(new DiagItem(DiagLevel.Warn, "Помеха: " + i.Title, i.Fix, i.Action, i.ActionText));

        // Сторонние программы
        Mark("Программы");
        foreach (var t in tools)
        {
            if (!t.IsInstalled) { items.Add(new DiagItem(DiagLevel.Info, $"{t.Title}: не установлено")); continue; }
            string upd;
            // Версия могла не записаться (инструмент поставлен до учета версий): тогда «последняя» не утверждаем
            try
            {
                await t.CheckAsync(ct);
                upd = t.UpdateAvailable ? $", доступна {t.Latest!.Version}"
                    : t.InstalledVersion == null ? $", последняя на GitHub {t.Latest!.Version}" : ", последняя версия";
            }
            catch (ToolException e) { upd = ", обновления не проверены: " + e.Message; }
            var running = t.IsRunning();
            var strategy = t is ZapretTool ? $", стратегия {ZapretTool.StrategyTitle(t.State.Strategy ?? ZapretTool.DefaultStrategy)}{(t.State.Games ? ", с играми" : "")}" : "";
            var level = t.State.Enabled && !running ? DiagLevel.Warn : DiagLevel.Info;
            var (act, actText) = t.State.Enabled && !running ? ($"tool:{t.Id}", "Запустить")
                               : t.UpdateAvailable ? ("tools", "Обновить") : ((string?)null, (string?)null);
            items.Add(new DiagItem(level, $"{t.Title}: {(running ? "работает" : t.State.Enabled ? "включено, но не работает" : "выключено")}",
                $"версия {t.InstalledVersion?.ToString() ?? "не записана"}{upd}{strategy}", act, actText));
        }

        Mark("Обновления");
        // Обновление CHIMERION
        var u = await UpdateChecker.CheckDetailedAsync(ct);
        items.Add(u.Status switch
        {
            UpdateStatus.Available => new DiagItem(DiagLevel.Warn, $"Доступна CHIMERION {u.Latest}", "Обновление ставится в программе и заработает после перезапуска", "update", "Обновить"),
            UpdateStatus.UpToDate => new DiagItem(DiagLevel.Ok, "Установлена последняя версия CHIMERION"),
            _ when u.Failure == UpdateFailure.BadSignature => new DiagItem(DiagLevel.Bad, "Подпись обновления неверна",
                (u.Reason ?? "") + ". Не устанавливайте это обновление и скачайте программу заново с chimerion.dev"),
            _ => new DiagItem(DiagLevel.Info, "Сервер обновлений недоступен", (u.Reason ?? "") + ". Это не мешает работе: программа проверит снова позже"),
        });

        for (int k = 0; k < items.Count; k++)
            if (marks.LastOrDefault(m => m.At <= k) is { Group: { } g }) items[k] = items[k] with { Group = g };
        return new DiagReport(items, snap.PublicIp is { Length: > 0 } ip && ip != "—" ? ip : null, DateTime.Now);
    }

    /// <summary>Отчет текстом для копирования и для GitHub: строки отчета и хвост журнала, без личных данных.</summary>
    public static string ToText(DiagReport r, IEnumerable<string> logTail, IEnumerable<string>? errors = null)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Отчет CHIMERION от {r.Taken:dd.MM.yyyy HH:mm}");
        sb.AppendLine();
        foreach (var i in r.Items)
        {
            var mark = i.Level switch { DiagLevel.Ok => "[ок]", DiagLevel.Warn => "[!]", DiagLevel.Bad => "[x]", _ => "[i]" };
            sb.AppendLine($"{mark} {i.Title}");
            if (i.Detail.Length > 0) sb.AppendLine("    " + i.Detail);
            if (i.More.Length > 0) sb.AppendLine("    " + i.More);
        }
        sb.AppendLine();
        sb.AppendLine(ConnectionProbe.Gate.Summary());
        var failures = errors?.ToList() ?? new List<string>();
        if (failures.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("Ошибки программы (error.log, последние):");
            foreach (var l in failures) sb.AppendLine(l);
        }
        var tail = logTail.ToList();
        if (tail.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("Журнал за 3 дня:");
            foreach (var l in tail) sb.AppendLine(l);
        }
        return HideSites(Sanitize(sb.ToString(), r.PublicIp), SafeWatchedHosts(), KnownServiceHosts());
    }

    /// <summary>Сайты из наблюдения (открывавшиеся у человека и скрытые им). Тесты подставляют свой список.</summary>
    internal static Func<IEnumerable<string>> WatchedHosts = () =>
    {
        var w = SiteWatch.Load();
        return w.Sites.Keys.Concat(w.Ignored);
    };

    private static IEnumerable<string> SafeWatchedHosts()
    {
        try { return WatchedHosts().ToList(); } catch (Exception) { return Array.Empty<string>(); }
    }

    /// <summary>Адреса проверяемых сервисов ИИ: не личные, без них отчет о сбое бесполезен.</summary>
    private static IEnumerable<string> KnownServiceHosts() =>
        new AppSettings().Targets.SelectMany(t => t.ExtraHosts.Prepend(t.Host));

    /// <summary>
    /// Названия сайтов, которые открывал человек, в отчете заменяются на «[сайт 1]», «[сайт 2]» (аудит P-04): отчет
    /// уходит в обращение и в открытый черновик на GitHub. Один сайт всегда под одним номером, его поддомены тоже;
    /// сервисы ИИ остаются как есть.
    /// </summary>
    internal static string HideSites(string text, IEnumerable<string> hosts, IEnumerable<string> keep)
    {
        var keepSet = new HashSet<string>(keep.Select(h => h.Trim().TrimEnd('.').ToLowerInvariant()), StringComparer.OrdinalIgnoreCase);
        var list = hosts.Select(h => (h ?? "").Trim().TrimEnd('.').ToLowerInvariant())
            .Where(h => h.Contains('.') && h.Length <= 253 && !keepSet.Contains(h) && !keepSet.Any(k => h.EndsWith("." + k)))
            .Distinct().OrderBy(h => h, StringComparer.Ordinal).ToList();
        if (list.Count == 0) return text;
        var number = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var hidden = 0;
        // Сначала длинные имена: «a.example.org» раньше «example.org»
        foreach (var host in list.OrderByDescending(h => h.Length))
        {
            var rx = new Regex($@"(?<![\w.-])(?:[\w-]+\.)*{Regex.Escape(host)}(?![\w-]|\.[\w-])", RegexOptions.IgnoreCase);
            text = rx.Replace(text, _ =>
            {
                if (!number.TryGetValue(host, out var n)) number[host] = n = list.IndexOf(host) + 1;
                hidden++;
                return $"[сайт {n}]";
            });
        }
        return hidden == 0 ? text : text + Environment.NewLine + "Названия сайтов из наблюдения заменены на [сайт N]." + Environment.NewLine;
    }

    /// <summary>Последние строки error.log (необработанные исключения): без них по отчету не видно, почему программа падала.</summary>
    public static List<string> RecentErrors() => RecentErrors(Storage.PathOf("error.log"), DateTime.Now);

    /// <summary>
    /// Последние записи error.log целиком, только за 14 дней: старые сбои прошлых версий уже не про эту программу.
    /// Запись начинается строкой с датой, за ней стек. Не больше 5 записей и 12 строк в каждой.
    /// </summary>
    internal static List<string> RecentErrors(string path, DateTime now)
    {
        try
        {
            if (!System.IO.File.Exists(path)) return new List<string>();
            var entries = new List<(DateTime At, List<string> Lines)>();
            foreach (var line in System.IO.File.ReadAllLines(path))
            {
                var m = System.Text.RegularExpressions.Regex.Match(line, @"^(\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2})Z? ");
                if (m.Success && DateTime.TryParse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var at))
                    entries.Add((at, new List<string> { line }));
                else if (entries.Count > 0) entries[^1].Lines.Add(line);
            }
            return entries.Where(e => now - e.At <= TimeSpan.FromDays(14)).TakeLast(5)
                .SelectMany(e => e.Lines.Take(12).Concat(e.Lines.Count > 12 ? new[] { "   …" } : Array.Empty<string>()))
                .Select(l => l.Length > 400 ? l[..400] + "…" : l).Select(PrivacyGuard.Scrub).ToList();
        }
        catch (Exception) { return new List<string>(); }
    }

    /// <summary>Название сервера из списка, если адреса в Windows — его адреса: Smart DNS, выставленный вручную.</summary>
    private static string? ManualServer(IReadOnlyCollection<IPAddress> current)
    {
        try
        {
            if (!System.IO.File.Exists(Storage.PathOf("servers.json"))) return null;
            var servers = Storage.LoadOrCreate("servers.json", () => new List<Models.DnsServer>());
            var cur = current.Select(a => a.ToString()).ToHashSet();
            return servers.FirstOrDefault(s => s.Primary.Length > 0 && cur.Contains(s.Primary))?.DisplayName is { } n ? $"«{n}»" : null;
        }
        catch (Exception) { return null; }
    }

    private static readonly Regex Ipv4 = new(@"\b(\d{1,3})\.(\d{1,3})\.(\d{1,3})\.(\d{1,3})\b", RegexOptions.Compiled);
    private static readonly Regex Ipv6 = new(@"(?<![\w:])[0-9a-fA-F:.%]+(?::[0-9a-fA-F:.%]*)+(?![\w:])", RegexOptions.Compiled);
    private static readonly Regex Email = new(@"[\w.+-]+@[\w-]+\.[\w.-]+", RegexOptions.Compiled);
    private static readonly Regex SecretHeader = new(@"(?im)\b(?:authorization|proxy-authorization|cookie|set-cookie)\s*:\s*[^\r\n]*", RegexOptions.Compiled);
    private static readonly Regex SecretValue = new(@"(?i)([""']?(?:password|passwd|pwd|пароль|token|access_token|refresh_token|api[_-]?key|secret|cookie|authorization)[""']?\s*[:=]\s*)(?:""[^""]*""|'[^']*'|[^\s&,;}]*)", RegexOptions.Compiled);
    private static readonly Regex Location = new(@"(?im)(?:город|city|region|регион|область|провайдер|provider)\s*[:=]\s*[^,;\r\n]+", RegexOptions.Compiled);

    /// <summary>Убирает адреса, учетные данные и известные личные данные из журнала и отчета.</summary>
    public static string Sanitize(string text, string? publicIp, string? userName = null, string? machineName = null)
    {
        if (!string.IsNullOrEmpty(publicIp))
        {
            text = text.Replace(publicIp, "[ваш IP]", StringComparison.OrdinalIgnoreCase);
            text = Regex.Replace(text, @"\[ваш IP\] \([^()\n]*\)", "[ваш IP] ([место скрыто])");
            text = Regex.Replace(text, @"(?<=: )[^:()\n]+ \(\[ваш IP\][^()\n]*\)", "[место скрыто] ([ваш IP])");
        }
        text = SecretHeader.Replace(text, "[учетные данные скрыты]");
        text = SecretValue.Replace(text, "$1[скрыто]");
        text = Location.Replace(text, "[место скрыто]");
        // Сначала IPv6: адрес может содержать IPv4 в конце.
        text = Ipv6.Replace(text, m => IPAddress.TryParse(m.Value, out var ip) && ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? "[IP]" : m.Value);
        text = Ipv4.Replace(text, m =>
        {
            int a = int.Parse(m.Groups[1].Value), b = int.Parse(m.Groups[2].Value);
            bool local = a == 10 || a == 127 || (a == 172 && b is >= 16 and <= 31) || (a == 192 && b == 168) || (a == 169 && b == 254)
                         || (a == 100 && b is >= 64 and <= 127);
            return local ? "[локальный IP]" : "[IP]";
        });
        // Место рядом с адресом («Нидерланды, Dronten ([IP])»). Фразы про DNS («Сторож: DNS системы сброшен ([IP])»)
        // местом не считаются: правило съедало само объяснение сбоя (аудит P-16)
        text = Regex.Replace(text, @"(?<=: )(?![^:()\n]*\bDNS\b)[^:()\n]+ \((?:\[IP\]|\[локальный IP\])[^()\n]*\)", "[место скрыто] ([IP])");
        text = Regex.Replace(text, @"(?:\[IP\]|\[локальный IP\]) \([^()\n]*\)", "[IP] ([место скрыто])");
        var user = userName ?? Environment.UserName;
        if (user.Length >= 1) text = Regex.Replace(text, $@"(?<=\\Users\\){Regex.Escape(user)}(?=\\|$)", "[пользователь]", RegexOptions.IgnoreCase);
        // Имя пользователя и компьютера встречаются не только в путях: в названии своего сервера из панели
        // («DNS CHIMERION — Ivanov PC»), в сообщениях Windows. Заменяется целое слово, общие имена вроде Admin не трогаем
        text = ReplaceName(text, user, "[пользователь]");
        text = ReplaceName(text, machineName ?? Environment.MachineName, "[компьютер]");
        text = UrlSecrets(text);
        return Email.Replace(text, "[почта]");
    }

    private static readonly HashSet<string> GenericNames = new(StringComparer.OrdinalIgnoreCase)
        { "user", "users", "admin", "administrator", "owner", "guest", "home", "default", "public", "system", "пользователь", "администратор" };

    private static string ReplaceName(string text, string? name, string mark)
    {
        name = name?.Trim();
        if (string.IsNullOrEmpty(name) || name.Length < 3 || GenericNames.Contains(name)) return text;
        return Regex.Replace(text, $@"(?<![\p{{L}}\p{{N}}_]){Regex.Escape(name)}(?![\p{{L}}\p{{N}}_])", mark, RegexOptions.IgnoreCase);
    }

    // Знак препинания в конце (точка, запятая, скобка) к адресу не относится
    private static readonly Regex Url = new(@"\b[a-z][a-z0-9+.-]{1,15}://[^\s""'<>«»]*[^\s""'<>«».,;:!?)\]]", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    // Ключ: от 16 знаков с цифрой и буквой, или от 20 знаков с маленькими буквами и хотя бы тремя большими внутри
    // слова (не после дефиса: Windows-Defender-Settings не ключ). Второе — ключи без единой цифры (у случайных
    // 24 знаков так примерно в 1,7% случаев) раньше проходили открыто, теперь пропускается около 1 на 100 000 (аудит P-08)
    private static readonly Regex TokenSegment = new(
        @"(?<=/)(?:(?=[A-Za-z0-9_-]*\d)(?=[A-Za-z0-9_-]*[A-Za-z])[A-Za-z0-9_-]{16,}|(?=[A-Za-z0-9_-]*[a-z])(?=(?:[A-Za-z0-9_-]*?[A-Za-z0-9][A-Z]){3})[A-Za-z0-9_-]{20,})(?=/|$)",
        RegexOptions.Compiled);

    /// <summary>
    /// Секреты в адресах: параметры после «?» (сеансы, ключи) и части пути, похожие на ключ доступа (личный адрес DoH
    /// вида https://dns.example/dns-query/ab12cd34…). Домен и обычный путь остаются: по ним видно, о каком сервисе речь.
    /// </summary>
    private static string UrlSecrets(string text) => Url.Replace(text, m =>
    {
        var u = m.Value;
        int q = u.IndexOfAny(new[] { '?', '#' });
        var tail = q >= 0 ? "?[скрыто]" : "";
        if (q >= 0) u = u[..q];
        int start = u.IndexOf("://", StringComparison.Ordinal) + 3;
        int slash = u.IndexOf('/', start);
        if (slash > 0) u = u[..slash] + TokenSegment.Replace(u[slash..], "[ключ]");
        return u + tail;
    });

    /// <summary>
    /// Ссылка на новый issue с заполненным текстом. Длина ссылки ограничена (браузеры и GitHub режут длинные),
    /// поэтому тело обрезается; полный отчет пользователь вставляет из буфера обмена.
    /// </summary>
    public static string IssueUrl(string title, string body, int maxLength = 7000)
    {
        const string cut = "\n\n(отчет обрезан: полный текст скопирован в буфер обмена, вставьте его сюда)";
        string Url(string b) => $"{IssuesUrl}?title={Uri.EscapeDataString(title)}&body={Uri.EscapeDataString(b)}";
        var url = Url(body);
        if (url.Length <= maxLength) return url;
        var lo = 0; var hi = body.Length;
        while (lo < hi) // самая длинная обрезка тела, которая влезает в лимит
        {
            var mid = (lo + hi + 1) / 2;
            if (Url(body[..mid] + cut).Length <= maxLength) lo = mid; else hi = mid - 1;
        }
        return Url(body[..lo] + cut);
    }
}
