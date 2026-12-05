using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;

namespace Dnex.Services.Tools;

/// <summary>
/// zapret-discord-youtube (github.com/Flowseal/zapret-discord-youtube): обход замедления YouTube и Discord.
/// Внутри winws.exe из zapret (bol-van) и драйвер WinDivert. Стратегии — файлы general*.bat: каждый запускает
/// winws.exe со своим набором параметров. CHIMERION эти bat-файлы не запускает (они вызывают service.bat, который
/// может ждать ответа в консоли), а берет из них строку запуска winws.exe, подставляет пути и запускает winws
/// сама, без окна. Нужны права администратора: WinDivert работает с сетевыми пакетами.
/// </summary>
public sealed class ZapretTool : Tool
{
    public override string Id => "zapret";
    public override string Title => "YouTube и Discord";
    public override string Repo => "Flowseal/zapret-discord-youtube";
    public override string Authors => "zapret-discord-youtube, авторы bol-van и Flowseal, лицензия MIT; WinDivert, basil00, лицензия LGPL 3 или GPL 2 на выбор";

    public const string DefaultStrategy = "general.bat";
    /// <summary>Игровой фильтр выключен: service.bat подставляет вместо диапазона портов заглушку 12.</summary>
    private const string GamesOff = "12";
    private const string GamesOn = "1024-65535";

    /// <summary>
    /// Путь без кириллицы и пробелов: winws с ними не работает (так пишет автор сборки), а профиль пользователя
    /// бывает с русским именем. Копия данных для тестов (DNEX_DATA_DIR) держит zapret у себя.
    /// </summary>
    public static string Dir => Environment.GetEnvironmentVariable("DNEX_DATA_DIR") is { Length: > 0 }
        ? Path.Combine(Storage.Dir, "tools", "zapret")
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "DNEX", "zapret");
    private static string Bin => Path.Combine(Dir, "bin") + Path.DirectorySeparatorChar;
    internal static string BinDir => Bin;
    private static string Lists => Path.Combine(Dir, "lists") + Path.DirectorySeparatorChar;

    public override bool IsInstalled => File.Exists(Path.Combine(Bin, "winws.exe"));
    public override bool NeedsAdmin => true;

    public override bool IsRunning() => WinwsCount() > 0;

    /// <summary>Сколько копий winws.exe запущено. Больше одной — две копии обхода мешают друг другу.</summary>
    public static int WinwsCount()
    {
        var list = Process.GetProcessesByName("winws");
        foreach (var p in list) p.Dispose();
        return list.Length;
    }

    /// <summary>
    /// Что мешает обходу: служба zapret из service.bat (запускает свою копию, обычно при старте Windows, и CHIMERION
    /// ею не управляет) или несколько копий winws сразу. Null — помех нет.
    /// </summary>
    public static string? Conflict() => ConflictText(ForeignServiceInstalled());

    /// <summary>Conflict без ожидания sc.exe в потоке окна (аудит T-09): служба спрашивается в фоне, ответ помнится 30 с.</summary>
    public static async Task<string?> ConflictAsync() => ConflictText(await ForeignServiceInstalledAsync());

    private static string? ConflictText(bool service)
    {
        if (service)
            return "Установлена служба zapret из service.bat: она запускает свою копию обхода, и две копии мешают друг другу. Удалите ее: service.bat → Remove Services";
        if (WinwsCount() > 1)
            return "Запущено несколько копий zapret (winws.exe), они мешают друг другу. Выключите обход и включите снова";
        return null;
    }

    protected override ReleaseAsset? PickAsset(Release r) =>
        r.Assets.FirstOrDefault(a => a.Name.StartsWith("zapret-discord-youtube", StringComparison.OrdinalIgnoreCase) && a.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase));

    /// <summary>Стратегии из установленной сборки: файлы general*.bat, основная первой.</summary>
    public IReadOnlyList<string> Strategies() => !Directory.Exists(Dir) ? Array.Empty<string>() :
        Directory.GetFiles(Dir, "general*.bat").Select(Path.GetFileName).OfType<string>()
            .OrderBy(f => f == DefaultStrategy ? 0 : 1).ThenBy(f => f, StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>
    /// Имя файла стратегии из настроек: только файл general*.bat в папке сборки, без путей. Стратегия запускается
    /// с правами администратора, и строка вида «..\..\другой.bat» из испорченного tools.json не должна выводить за папку.
    /// </summary>
    public static bool IsStrategyName(string? name) =>
        !string.IsNullOrEmpty(name) && Path.GetFileName(name) == name && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0
        && name.StartsWith("general", StringComparison.OrdinalIgnoreCase) && name.EndsWith(".bat", StringComparison.OrdinalIgnoreCase);

    /// <summary>Имя стратегии для списка: «general.bat» — «Основная», «general (ALT2).bat» — «ALT2».</summary>
    public static string StrategyTitle(string file)
    {
        var name = Path.GetFileNameWithoutExtension(file);
        var open = name.IndexOf('(');
        return open < 0 ? "Основная" : name[(open + 1)..].TrimEnd(')', ' ');
    }

    /// <summary>
    /// Параметры winws.exe из bat-файла стратегии: строки с «^» в конце склеиваются, берется все после
    /// "%BIN%winws.exe", переменные заменяются путями. Null, если строки запуска в файле нет.
    /// </summary>
    public static string? ParseArgs(string bat, string bin, string lists, bool games)
    {
        var text = bat.Replace("\r\n", "\n").Replace("^\n", " ");
        const string marker = "\"%BIN%winws.exe\"";
        var line = text.Split('\n').FirstOrDefault(l => l.Contains(marker, StringComparison.OrdinalIgnoreCase));
        if (line == null) return null;
        var args = line[(line.IndexOf(marker, StringComparison.OrdinalIgnoreCase) + marker.Length)..].Trim();
        args = UnescapeCmd(args);
        var range = games ? GamesOn : GamesOff;
        return args.Replace("%BIN%", bin, StringComparison.OrdinalIgnoreCase)
                   .Replace("%LISTS%", lists, StringComparison.OrdinalIgnoreCase)
                   .Replace("%GameFilterTCP%", range, StringComparison.OrdinalIgnoreCase)
                   .Replace("%GameFilterUDP%", range, StringComparison.OrdinalIgnoreCase)
                   .Replace("%GameFilter%", range, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Ключи winws из стратегий сборки zapret (general*.bat). Других задание с правами не запускает: среди
    /// остальных ключей есть запись файлов (--debug=@файл, --wf-save, --pidfile) и чтение ключей из файла (@файл).</summary>
    internal static readonly HashSet<string> AllowedWinwsOptions = new(StringComparer.Ordinal)
    {
        "--new", "--wf-tcp", "--wf-udp", "--filter-tcp", "--filter-udp", "--filter-l3", "--filter-l7", "--ip-id",
        "--hostlist", "--hostlist-exclude", "--hostlist-domains", "--hostlist-exclude-domains", "--ipset", "--ipset-exclude",
        "--dpi-desync", "--dpi-desync-repeats", "--dpi-desync-fooling", "--dpi-desync-cutoff", "--dpi-desync-any-protocol",
        "--dpi-desync-split-pos", "--dpi-desync-split-seqovl", "--dpi-desync-split-seqovl-pattern", "--dpi-desync-badseq-increment",
        "--dpi-desync-fake-tls", "--dpi-desync-fake-tls-mod", "--dpi-desync-fake-http", "--dpi-desync-fake-quic",
        "--dpi-desync-fake-unknown", "--dpi-desync-fake-unknown-udp", "--dpi-desync-fake-discord", "--dpi-desync-fake-stun",
        "--dpi-desync-hostfakesplit-mod", "--dpi-desync-fakedsplit-pattern",
    };

    /// <summary>
    /// Можно ли запустить winws с правами администратора с этими параметрами: каждый ключ из <see cref="AllowedWinwsOptions"/>,
    /// ничего не читается из файла ключей («@»), а пути к файлам только внутри защищенной копии bin и папки списков.
    /// </summary>
    internal static bool SafeArgs(string args, string bin, string lists)
    {
        if (string.IsNullOrWhiteSpace(args)) return false;
        string Full(string p) { try { return Path.GetFullPath(p); } catch (Exception) { return ""; } }
        var roots = new[] { Full(bin), Full(lists) }.Where(r => r.Length > 0)
            .Select(r => r.EndsWith(Path.DirectorySeparatorChar) ? r : r + Path.DirectorySeparatorChar).ToArray();
        foreach (var token in SplitArgs(args))
        {
            if (!token.StartsWith("--", StringComparison.Ordinal)) return false;
            var eq = token.IndexOf('=');
            var name = eq < 0 ? token : token[..eq];
            if (!AllowedWinwsOptions.Contains(name)) return false;
            if (eq < 0) continue;
            var value = token[(eq + 1)..];
            if (value.StartsWith('@')) return false;
            if (value.IndexOfAny(new[] { '\\', '/', ':' }) < 0) continue;
            // Значение с путем: целиком файл внутри разрешенных папок (без «..» и чужих дисков)
            var full = Full(value);
            if (full.Length == 0 || !roots.Any(r => full.StartsWith(r, StringComparison.OrdinalIgnoreCase))) return false;
        }
        return true;
    }

    /// <summary>Строка параметров по словам, как ее делит Windows для программы: пробелы вне кавычек, кавычки снимаются.</summary>
    internal static List<string> SplitArgs(string args)
    {
        var list = new List<string>();
        var sb = new System.Text.StringBuilder();
        bool quoted = false, any = false;
        foreach (var c in args)
        {
            if (c == '"') { quoted = !quoted; any = true; continue; }
            if (char.IsWhiteSpace(c) && !quoted)
            {
                if (any) list.Add(sb.ToString());
                sb.Clear(); any = false;
                continue;
            }
            sb.Append(c); any = true;
        }
        if (any) list.Add(sb.ToString());
        return list;
    }

    /// <summary>Как cmd читает строку: вне кавычек «^» экранирует следующий символ («^!» дает «!»).</summary>
    private static string UnescapeCmd(string s)
    {
        var sb = new System.Text.StringBuilder(s.Length);
        bool quoted = false;
        for (int i = 0; i < s.Length; i++)
        {
            var c = s[i];
            if (c == '"') quoted = !quoted;
            else if (c == '^' && !quoted && i + 1 < s.Length) { sb.Append(s[++i]); continue; }
            sb.Append(c);
        }
        return sb.ToString();
    }

    // ---------- Свои сайты и обход по адресам ----------

    private const string UserList = "list-general-user.txt";
    private const string Placeholder = "domain.example.abc";
    private const string BuiltMark = "# Собрано CHIMERION";

    /// <summary>
    /// Свои сайты для обхода. Хранятся в настройках CHIMERION отдельно от наборов; в первый раз переносятся из файла
    /// списка zapret (туда их могли вписать раньше вручную или прежней версией CHIMERION).
    /// </summary>
    public IReadOnlyList<string> UserDomains()
    {
        if (State.OwnSites != null) return State.OwnSites;
        var p = Path.Combine(Lists, UserList);
        if (!File.Exists(p)) return Array.Empty<string>();
        return OwnFromList(File.ReadAllLines(p));
    }

    /// <summary>
    /// Свои сайты из файла списка. Файл, собранный CHIMERION, идет в порядке BuildList: сначала свои сайты, затем адреса
    /// обновлений, наборы и большие списки. Считать своим можно только то, что стоит до адресов обновлений: иначе наборы
    /// и большие списки навсегда становятся «своими» и окно строит по строке на десятки тысяч доменов.
    /// </summary>
    internal static List<string> OwnFromList(IEnumerable<string> lines)
    {
        var all = lines.Select(l => l.Trim()).ToList();
        var sites = all.Where(l => l.Length > 0 && !l.StartsWith('#') && l != Placeholder).ToList();
        if (all.Any(l => l.StartsWith(BuiltMark, StringComparison.Ordinal)))
        {
            var end = sites.IndexOf(UpdateHosts[0]);
            if (end >= 0) sites.RemoveRange(end, sites.Count - end);
        }
        return sites;
    }

    /// <summary>
    /// Перед первой перезаписью свои сайты переносятся из файла в настройки: дальше файл только собирается и обратно не
    /// читается. Прежний файл остается копией рядом, потому что в новый список попадет только выбранное в настройках.
    /// </summary>
    private void MoveOwnSitesToState()
    {
        if (State.OwnSites != null) return;
        var own = UserDomains().ToList();
        var path = Path.Combine(Lists, UserList);
        try { if (File.Exists(path) && !File.Exists(path + ".backup")) File.Copy(path, path + ".backup"); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        State.OwnSites = own;
        SaveState();
    }

    /// <summary>Сколько доменов уйдет в обход: свои плюс домены выбранных наборов (без повторов).</summary>
    public int SitesCount(Dnex.Services.BypassCatalog.Data? catalog) => BuildList(catalog).Count;

    /// <summary>
    /// Адреса, с которых CHIMERION скачивает обновления: быстрые исправления с Cloudflare R2 и релизы с GitHub. Всегда в
    /// списке обхода, даже если их нет в своих сайтах: у части провайдеров Cloudflare замедлен, и обновление шло 1 КБ/с.
    /// </summary>
    public static readonly string[] UpdateHosts = { "r2.dev", "github.com", "githubusercontent.com" };

    private List<string> BuildList(Dnex.Services.BypassCatalog.Data? catalog)
    {
        var all = new List<string>(UserDomains());
        all.AddRange(UpdateHosts);
        all.AddRange(Dnex.Services.BypassCatalog.DomainsOf(catalog, State.Groups));
        foreach (var l in State.BigLists.Select(RemoteLists.Get).OfType<RemoteList>().Where(l => !l.IsIp))
            all.AddRange(RemoteLists.Cached(l));
        return all.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>
    /// Сохраняет свои сайты и выбранные наборы и пересобирает список для winws. Если обход работает,
    /// он перезапускается, чтобы список сразу применился.
    /// </summary>
    public async Task SaveSitesAsync(IEnumerable<string> own, IEnumerable<string> groups, IEnumerable<string> bigLists, Dnex.Services.BypassCatalog.Data? catalog)
    {
        State.OwnSites = own.Select(Dnex.Services.SplitDns.Clean).Where(d => d.Length > 0).Distinct().ToList();
        State.Groups = groups.Distinct().ToList();
        State.BigLists = bigLists.Distinct().ToList();
        SaveState();
        foreach (var l in State.BigLists.Select(RemoteLists.Get).OfType<RemoteList>()) await RemoteLists.EnsureAsync(l);
        WriteUserList(catalog);
        // Перезапуск одним куском: два быстрых нажатия «В zapret» иначе запускали две копии winws.exe, вторая падала с кодом -1
        await _winws.RunAsync(async () => { if (IsRunning() && State.Enabled) { await StopAsync(); await StartAsync(); } });
    }

    /// <summary>Запуск, остановка и перезапуск winws.exe идут по одному: две копии одновременно не уживаются (драйвер WinDivert один).</summary>
    private readonly AsyncGate _winws = new();

    /// <summary>
    /// Файл lists\list-general-user.txt, на который ссылаются все стратегии: свои сайты и наборы. Пустой список
    /// заменяется заглушкой: пустой файл winws не принимает (так пишет и сборка).
    /// </summary>
    private void WriteUserList(Dnex.Services.BypassCatalog.Data? catalog)
    {
        MoveOwnSitesToState();
        var list = BuildList(catalog);
        Directory.CreateDirectory(Lists);
        var text = "# Never leave this file empty\r\n" + BuiltMark + ": свои сайты и готовые наборы. Правьте в CHIMERION, ручные правки перезапишутся\r\n" +
                   string.Join("\r\n", list.Count > 0 ? list : new List<string> { Placeholder }) + "\r\n";
        try { File.WriteAllText(Path.Combine(Lists, UserList), text); }
        catch (UnauthorizedAccessException) { throw new ToolException($"Нет прав на папку {Dir}: запустите CHIMERION с правами администратора"); }
    }

    /// <summary>
    /// Сколько покрывает запущенный обход: сайты (основной список сборки и ваши «Сайты для обхода») и, если включен
    /// обход по адресам, сети из ipset-all.txt. Для шапки главного окна.
    /// </summary>
    public (int Sites, int Networks) Coverage(Dnex.Services.BypassCatalog.Data? catalog)
    {
        static int Lines(string path)
        {
            try
            {
                return File.Exists(path)
                    ? File.ReadLines(path).Count(l => l.Length > 0 && l[0] != '#' && !l.StartsWith("203.0.113.113") && !l.StartsWith("domain.example"))
                    : 0;
            }
            catch (Exception) { return 0; }
        }
        return (DistinctSites(), State.IpSet ? CachedLines(Path.Combine(Lists, "ipset-all.txt"), Lines) : 0);
    }

    private static (string Key, int Count)? _netsCache;

    /// <summary>Число строк ipset-all.txt пересчитывается только при изменении файла (аудит T-09): шапка спрашивает часто.</summary>
    private static int CachedLines(string path, Func<string, int> count)
    {
        string key;
        try { key = File.Exists(path) ? $"{path}|{new FileInfo(path).Length}:{File.GetLastWriteTimeUtc(path).Ticks}" : "-"; }
        catch (Exception) { return 0; }
        if (_netsCache is { } c && c.Key == key) return c.Count;
        var n = count(path);
        _netsCache = (key, n);
        return n;
    }

    private static (string Key, int Count)? _sitesCache;

    /// <summary>
    /// Сколько разных сайтов в списках, которые сейчас читает winws: основной список сборки и свой список. Раньше
    /// число складывалось из двух списков, повторы считались дважды, и в счет всегда шли три адреса обновлений
    /// CHIMERION (аудит T-15). Пересчет только при изменении файлов: списки бывают в сотни тысяч строк.
    /// </summary>
    private static int DistinctSites()
    {
        var files = new[] { Path.Combine(Lists, "list-general.txt"), Path.Combine(Lists, UserList) };
        string key;
        try { key = string.Join("|", files.Select(f => File.Exists(f) ? $"{new FileInfo(f).Length}:{File.GetLastWriteTimeUtc(f).Ticks}" : "-")); }
        catch (Exception) { return 0; }
        if (_sitesCache is { } c && c.Key == key) return c.Count;
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in files)
        {
            try
            {
                if (!File.Exists(f)) continue;
                foreach (var raw in File.ReadLines(f))
                {
                    var l = raw.Trim();
                    if (l.Length == 0 || l[0] == '#' || l.StartsWith("203.0.113.113") || l.StartsWith("domain.example") || l == Placeholder) continue;
                    set.Add(l);
                }
            }
            catch (Exception) { }
        }
        foreach (var h in UpdateHosts) set.Remove(h);
        _sitesCache = (key, set.Count);
        return set.Count;
    }

    /// <summary>
    /// Обход по адресам: в ipset-all.txt либо полный список сборки (ipset-all.txt.backup, в нем и сети Cloudflare),
    /// либо заглушка, как в сборке по умолчанию (режим «none» в service.bat).
    /// </summary>
    private void ApplyIpSet()
    {
        var target = Path.Combine(Lists, "ipset-all.txt");
        var full = Path.Combine(Lists, "ipset-all.txt.backup");
        // Внешний список адресов, если выбран и уже скачан; иначе список сборки
        var remote = State.IpSetSource is { } id && RemoteLists.Get(id) is { IsIp: true } rl ? RemoteLists.CachedPath(rl) : null;
        try
        {
            if (State.IpSet && remote != null) File.Copy(remote, target, overwrite: true);
            else if (State.IpSet && File.Exists(full)) File.Copy(full, target, overwrite: true);
            else File.WriteAllText(target, "203.0.113.113/32\r\n");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Файл занят или нет прав: остается как был, обход запускается. Раньше молча (аудит T-07)
            ReportListFailure("Список адресов (ipset-all.txt) не обновлен: " + (e is UnauthorizedAccessException ? "нет прав на запись в папку " + Lists : e.Message));
        }
    }

    /// <summary>Сообщение в журнал программы о списке, который не удалось записать. Подписывается главное окно.</summary>
    internal static Action<string>? ListWarning;

    /// <summary>Списки обновились в фоне и обход перезапущен (или новые списки применятся при следующем включении).</summary>
    internal static Action<string>? ListNotice;

    private int _refreshing;

    /// <summary>
    /// Докачать устаревшие списки в фоне (аудит T-10). Если хоть один изменился и обход работает, он перезапускается
    /// тихо: с правами напрямую, без них заданием Планировщика. Запроса прав в фоне нет никогда: без заданий новые
    /// списки применятся при следующем включении. Во время подбора стратегии не перезапускаем.
    /// </summary>
    private void RefreshListsLater(List<RemoteList> stale)
    {
        if (stale.Count == 0 || Interlocked.Exchange(ref _refreshing, 1) == 1) return;
        // Без переноса контекста: иначе фоновая задача унаследует отметку «очередь уже занята» (AsyncGate) от текущего
        // запуска и потом перезапустила бы обход мимо очереди
        using (ExecutionContext.SuppressFlow())
            _ = Task.Run(async () =>
            {
                try { await RefreshListsCoreAsync(stale); }
                catch (Exception e) { ReportListFailure("Фоновое обновление списков не удалось: " + e.Message); }
                finally { Volatile.Write(ref _refreshing, 0); }
            });
    }

    /// <summary>Подменяется в тестах: скачивание одного списка.</summary>
    internal static Func<RemoteList, Task> EnsureList = l => RemoteLists.EnsureAsync(l);

    internal async Task<bool> RefreshListsCoreAsync(List<RemoteList> stale)
    {
        bool changed = false;
        foreach (var l in stale)
        {
            var before = RemoteLists.Stamp(l);
            await EnsureList(l);
            if (RemoteLists.Stamp(l) != before) changed = true;
        }
        if (!changed) return false;
        return await _winws.RunAsync(async () =>
        {
            if (!IsRunning() || !State.Enabled || Picking) return false;
            if (!DnsSwitcher.IsAdmin() && !await ZapretTask.ReadyAsync())
            {
                Notice("Списки сайтов обновлены, применятся при следующем включении обхода");
                return false;
            }
            await StopCoreAsync();
            var ok = await RestartSilentlyCoreAsync();
            Notice(ok ? "Списки сайтов обновлены, обход перезапущен" : "Списки сайтов обновлены, но обход не перезапустился. Включите его снова");
            return ok;
        });
    }

    private static void Notice(string message)
    {
        try { ListNotice?.Invoke(message); } catch (Exception) { }
    }
    private static readonly HashSet<string> ReportedFailures = new();

    /// <summary>Одно и то же сообщение — один раз за сеанс: обход запускается часто.</summary>
    internal static void ReportListFailure(string message)
    {
        lock (ReportedFailures) if (!ReportedFailures.Add(message)) return;
        try { ListWarning?.Invoke(message); } catch (Exception) { }
    }

    /// <summary>Пользовательские списки, на которые ссылаются стратегии. Без них winws не стартует; содержимое как у service.bat.</summary>
    private static void EnsureUserLists()
    {
        Directory.CreateDirectory(Lists);
        void Make(string name, string content) { var p = Path.Combine(Lists, name); if (!File.Exists(p)) File.WriteAllText(p, content); }
        Make("ipset-exclude-user.txt", "203.0.113.113/32\r\n");
        Make("list-general-user.txt", "# Never leave this file empty\r\ndomain.example.abc\r\n");
        Make("list-exclude-user.txt", "domain.example.abc\r\n");
    }

    /// <summary>Служба zapret, поставленная через service.bat: тогда обходом уже управляет она, две копии мешают друг другу.</summary>
    internal static bool ForeignServiceInstalled()
    {
        bool value;
        try
        {
            using var p = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "sc.exe"), "query zapret")
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!;
            p.StandardOutput.ReadToEnd();
            p.WaitForExit(5000);
            value = p.ExitCode == 0;
        }
        catch (Exception) { value = false; }
        _service = new ServiceAnswer(DateTime.Now, value);
        return value;
    }

    private sealed record ServiceAnswer(DateTime At, bool Value);
    private static volatile ServiceAnswer? _service;
    internal static readonly TimeSpan ServiceAnswerTime = TimeSpan.FromSeconds(30);

    /// <summary>Последний известный ответ про чужую службу (без нового запроса). Null — еще не спрашивали.</summary>
    internal static bool? ForeignServiceKnown => _service?.Value;

    /// <summary>Есть ли чужая служба, вне потока окна (аудит T-09). Ответ не старше 30 с берется из памяти.</summary>
    internal static Task<bool> ForeignServiceInstalledAsync() =>
        _service is { } s && DateTime.Now - s.At < ServiceAnswerTime ? Task.FromResult(s.Value) : Task.Run(ForeignServiceInstalled);

    public override Task StartAsync() => _winws.RunAsync(StartCoreAsync);

    private async Task StartCoreAsync()
    {
        await Task.Run(EnsureNoForeignService); // sc.exe отвечает до 5 с: не в потоке окна (аудит T-09)
        if (IsRunning())
        {
            if (State.Enabled) return; // уже работает наша копия (например, после перезапуска CHIMERION)
            throw new ToolException("winws.exe уже запущен другой программой или вручную. Закройте его, чтобы CHIMERION управляла обходом сама");
        }
        var strategy = SavedStrategy();
        if (!DnsSwitcher.IsAdmin())
        {
            var args = await PrepareAsync(strategy, State.Games);
            if (await StartViaTaskAsync()) return;
            await ExecAsync(args); // задание не сработало: как раньше, Windows спросит права
            return;
        }
        await LaunchAsync(strategy, State.Games);
    }

    /// <summary>
    /// Перезапуск без участия человека: с правами напрямую, без них только через готовое задание Планировщика.
    /// Запрос прав Windows здесь не показывается никогда, даже если задание не сработало. True: обход снова работает.
    /// </summary>
    public Task<bool> RestartSilentlyAsync() => _winws.RunAsync(RestartSilentlyCoreAsync);

    private async Task<bool> RestartSilentlyCoreAsync()
    {
        if (IsRunning() || await Task.Run(ForeignServiceInstalled)) return IsRunning();
        var strategy = SavedStrategy();
        if (DnsSwitcher.IsAdmin()) { await LaunchAsync(strategy, State.Games); return IsRunning(); }
        if (!await ZapretTask.ReadyAsync()) return false;
        await PrepareAsync(strategy, State.Games);
        SaveState();
        if (!await ZapretTask.RunAsync(ZapretTask.StartName)) return false;
        for (int i = 0; i < 40 && !IsRunning(); i++) await Task.Delay(250);
        return IsRunning();
    }

    /// <summary>Стратегия из настроек, если такой файл есть в сборке, иначе основная.</summary>
    private string SavedStrategy() =>
        IsStrategyName(State.Strategy) && File.Exists(Path.Combine(Dir, State.Strategy!)) ? State.Strategy! : DefaultStrategy;

    /// <summary>
    /// Запуск через задание Планировщика (см. <see cref="ZapretTask"/>). Заданий нет — Windows один раз спросит права,
    /// чтобы их создать, дальше обход включается без вопросов. False — задание не помогло, нужен обычный запуск.
    /// </summary>
    private async Task<bool> StartViaTaskAsync()
    {
        try
        {
            if (!await ZapretTask.ReadyAsync() && !await ZapretTask.CreateAsync()) return false;
        }
        catch (UacDeclinedException) { throw new ToolException("Права администратора не выданы: без них zapret не работает"); }
        SaveState(); // задание берет стратегию и игровой фильтр из tools.json
        if (!await ZapretTask.RunAsync(ZapretTask.StartName)) return false;
        for (int i = 0; i < 40 && !IsRunning(); i++) await Task.Delay(250);
        return IsRunning();
    }

    /// <summary>
    /// Работа по заданию Планировщика: процесс CHIMERION с правами администратора, без окна. start — запустить winws
    /// по сохраненной стратегии (списки уже подготовила обычная копия программы), stop — остановить winws и драйвер.
    /// Возвращает код завершения процесса.
    /// </summary>
    public static int RunHelper(string verb)
    {
        if (!DnsSwitcher.IsAdmin()) return 2;
        try
        {
            if (verb == "stop")
            {
                foreach (var p in Process.GetProcessesByName("winws"))
                    using (p) try { p.Kill(); p.WaitForExit(3000); } catch (Exception) { }
                using var sc = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "sc.exe"), "stop WinDivert")
                                             { UseShellExecute = false, CreateNoWindow = true });
                sc?.WaitForExit(5000);
                return 0;
            }
            if (verb != "start") return 2;
            // С правами запускается только winws из защищенной копии: файл в ProgramData мог подменить любой процесс
            if (!ZapretTask.IsHelperCopy) return 2;
            if (WinwsCount() > 0) return 0;
            var z = new ZapretTool();
            if (!z.IsInstalled || ForeignServiceInstalled()) return 1;
            var strategy = z.SavedStrategy();
            var bin = ZapretTask.HelperBin;
            var args = ParseArgs(File.ReadAllText(Path.Combine(Dir, strategy)), bin, Lists, z.State.Games);
            // Файл стратегии лежит в ProgramData, туда пишет любой процесс: с правами запускаются только ключи из
            // настоящих стратегий zapret. Незнакомое: отказ, и программа включит обход обычным запуском с вопросом Windows
            if (args == null || !SafeArgs(args, bin, Lists)) return 1;
            using var proc = Process.Start(new ProcessStartInfo(Path.Combine(bin, "winws.exe"), args) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Bin });
            Thread.Sleep(2000);
            return proc == null || proc.HasExited ? 1 : 0;
        }
        catch (Exception) { return 1; }
    }

    /// <summary>Текст для карточки обхода: служба мешает, и рядом кнопка, которая ее удаляет.</summary>
    public const string ServiceCardText =
        "Установлена служба zapret из service.bat: она запускает свою копию обхода, и CHIMERION не может включить свой. Нажмите «Удалить службу zapret», Windows спросит права";

    /// <summary>
    /// Удаление службы zapret, поставленной через service.bat (то же, что Remove Services там): остановить и удалить.
    /// Остановка службы закрывает и ее winws. Нужны права администратора, Windows спросит их один раз.
    /// </summary>
    public static async Task RemoveForeignServiceAsync()
    {
        const string script = "& sc.exe stop zapret | Out-Null\nStart-Sleep -Seconds 2\n& sc.exe delete zapret | Out-Null\nexit $LASTEXITCODE";
        try { await DnsSwitcher.RunPsAsync(script, elevated: true); }
        catch (UacDeclinedException) { throw new ToolException("Права администратора не выданы: без них службу zapret не удалить"); }
        for (int i = 0; i < 10 && ForeignServiceInstalled(); i++) await Task.Delay(300);
        if (ForeignServiceInstalled())
            throw new ToolException("Служба zapret еще не удалена: закройте окно «Службы», если оно открыто, или перезагрузите компьютер");
    }

    private static void EnsureNoForeignService()
    {
        if (ForeignServiceInstalled())
            throw new ToolException("Установлена служба zapret из service.bat. Удалите ее там (Remove Services), чтобы CHIMERION управляла обходом сама");
    }

    /// <summary>Запуск winws.exe со стратегией strategy. Выбор пользователя (State) не меняется.</summary>
    private async Task LaunchAsync(string strategy, bool games) => await ExecAsync(await PrepareAsync(strategy, games));

    /// <summary>Подготовка к запуску: списки и строка параметров winws. Файлы пишет обычная копия программы, без прав.</summary>
    private async Task<string> PrepareAsync(string strategy, bool games)
    {
        if (!IsInstalled) throw NotInstalled();
        if (!IsStrategyName(strategy)) throw new ToolException($"Некорректное имя стратегии: {strategy}");
        // Аудит T-10: раньше все большие списки обновлялись до запуска, и при медленном GitHub включение висело минуту
        // и больше без отмены. Теперь сразу качаются только списки, которых еще нет совсем (без них обход по ним не
        // работает). Устаревшие обход берет прежними, а свежие докачиваются в фоне после запуска
        var big = State.BigLists.Append(State.IpSet ? State.IpSetSource : null).OfType<string>().Select(RemoteLists.Get).OfType<RemoteList>().ToList();
        foreach (var l in big.Where(l => RemoteLists.CachedPath(l) == null))
            await RemoteLists.EnsureAsync(l);
        RefreshListsLater(big.Where(RemoteLists.IsStale).ToList());
        ApplyIpSet();
        // Наборы могли обновиться с прошлого запуска: список пересобирается из последних принятых
        // Список пишется всегда: в нем адреса обновлений CHIMERION, даже если своих сайтов нет
        try { WriteUserList(Dnex.Services.BypassCatalog.LoadCached()); }
        catch (ToolException e) { ReportListFailure("Список сайтов для обхода не обновлен, работает прежний. " + e.Message); }
        var args = ParseArgs(await File.ReadAllTextAsync(Path.Combine(Dir, strategy)), Bin, Lists, games)
                   ?? throw new ToolException($"В стратегии {strategy} не нашлась строка запуска winws.exe. Возможно, формат сборки изменился");
        EnsureUserLists();
        return args;
    }

    /// <summary>Запуск winws.exe: с правами напрямую, без них через запрос Windows.</summary>
    private async Task ExecAsync(string args)
    {
        var exe = Path.Combine(Bin, "winws.exe");
        var psi = DnsSwitcher.IsAdmin()
            ? new ProcessStartInfo(exe, args) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Bin }
            : new ProcessStartInfo(exe, args) { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden, WorkingDirectory = Bin };
        Process? proc;
        try { proc = Process.Start(psi); }
        catch (Win32Exception e) when (e.NativeErrorCode == 1223) { throw new ToolException("Права администратора не выданы: без них zapret не работает"); }
        catch (Exception e) { throw new ToolException("Не удалось запустить winws.exe: " + e.Message + ". Возможно, антивирус удалил файлы WinDivert"); }
        using (proc)
        {
            await Task.Delay(2000);
            if (proc == null || proc.HasExited)
                throw new ToolException($"winws.exe сразу завершился (код {proc?.ExitCode}). Частые причины: антивирус удалил WinDivert (добавьте папку {Dir} в исключения), драйвер заблокировала «Целостность памяти» Windows или уже работает другая программа обхода (GoodbyeDPI, другой zapret)");
        }
    }

    // ---------- Подбор стратегии ----------

    /// <summary>
    /// Итог проверки стратегии: открылись ли YouTube и Discord, какие из ваших сайтов догрузились полностью, и за
    /// сколько. File = null — проверка без обхода.
    /// </summary>
    public sealed record StrategyResult(string? File, bool YouTube, bool Discord, long Ms,
        IReadOnlyList<string>? SitesOk = null, IReadOnlyList<string>? SitesFailed = null)
    {
        public string Title => File == null ? "Без обхода" : StrategyTitle(File);
        public int SitesTotal => (SitesOk?.Count ?? 0) + (SitesFailed?.Count ?? 0);
        /// <summary>Сколько всего открылось: YouTube, Discord и каждый ваш сайт по единице.</summary>
        public int Score => (YouTube ? 1 : 0) + (Discord ? 1 : 0) + (SitesOk?.Count ?? 0);
        public int MaxScore => 2 + SitesTotal;
    }

    /// <summary>Сколько своих сайтов проверять при подборе: каждая стратегия проверяется на всех, долго не ждем.</summary>
    private const int MaxPickSites = 8;

    // Что проверяем: сайт YouTube и сервер видео googlevideo; API, шлюз и CDN Discord. Для Discord любой
    // ответ HTTP означает, что соединение прошло (шлюз отвечает ошибкой на обычный запрос, это нормально)
    private static readonly string[] YouTubeUrls = { "https://www.youtube.com/", "https://redirector.googlevideo.com/report_mapping" };
    private static readonly string[] DiscordUrls = { "https://discord.com/api/v9/gateway", "https://gateway.discord.gg/", "https://cdn.discordapp.com/" };

    /// <summary>Запрос через новое соединение: ответ пришел за 7 секунд (сервер не 5xx) и сколько это заняло.</summary>
    private static async Task<(bool Ok, long Ms)> ProbeAsync(string url, CancellationToken ct)
    {
        using var http = new System.Net.Http.HttpClient(new System.Net.Http.SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromSeconds(5), AllowAutoRedirect = false, UseCookies = false,
        }) { Timeout = TimeSpan.FromSeconds(7) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) CHIMERION/0.1");
        var sw = Stopwatch.StartNew();
        try
        {
            using var resp = await http.GetAsync(url, System.Net.Http.HttpCompletionOption.ResponseHeadersRead, ct);
            return ((int)resp.StatusCode < 500, sw.ElapsedMilliseconds);
        }
        catch (Exception) when (!ct.IsCancellationRequested) { return (false, sw.ElapsedMilliseconds); }
    }

    /// <summary>
    /// Ваш сайт с этой стратегией: страница и ее самый большой файл (стили или скрипт) должны догрузиться полностью
    /// и без обрыва, всего не дольше 10 секунд. Так ловится и «не открывается вовсе», и «открывается, но
    /// не догружается» (замедление хостингов и Cloudflare обрывает загрузку на 15–30 КБ).
    /// </summary>
    private static async Task<(bool Ok, long Ms)> SiteLoadsAsync(string host, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(10));
        var sw = Stopwatch.StartNew();
        try
        {
            using var http = new System.Net.Http.HttpClient(new System.Net.Http.SocketsHttpHandler
            {
                AllowAutoRedirect = true, MaxAutomaticRedirections = 5, ConnectTimeout = TimeSpan.FromSeconds(5),
                AutomaticDecompression = System.Net.DecompressionMethods.None, UseCookies = false,
            });
            http.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/130.0 Safari/537.36");
            http.DefaultRequestHeaders.AcceptEncoding.ParseAdd("identity");
            var page = await Dnex.Services.SiteCheck.FetchAsync(http, $"https://{host}/", 1_500_000, cts.Token);
            if (page.Error != null || page.Stalled || page.Status >= 500) return (false, sw.ElapsedMilliseconds);
            var asset = System.Text.RegularExpressions.Regex.Match(page.Body, @"(?:src|href)=""(/[^""/][^""]*?\.(?:css|js))""");
            if (asset.Success)
            {
                var f = await Dnex.Services.SiteCheck.FetchAsync(http, $"https://{host}{asset.Groups[1].Value}", 3_000_000, cts.Token);
                if (f.Error != null || f.Stalled) return (false, sw.ElapsedMilliseconds);
            }
            return (true, sw.ElapsedMilliseconds);
        }
        catch (Exception) when (!ct.IsCancellationRequested) { return (false, sw.ElapsedMilliseconds); }
    }

    /// <summary>Проверка YouTube, Discord и ваших сайтов сейчас (с тем обходом, что запущен, или без него).</summary>
    public static async Task<StrategyResult> MeasureAsync(string? file, CancellationToken ct, IReadOnlyList<string>? sites = null)
    {
        var yt = YouTubeUrls.Select(u => ProbeAsync(u, ct)).ToList();
        var dc = DiscordUrls.Select(u => ProbeAsync(u, ct)).ToList();
        var own = (sites ?? Array.Empty<string>()).Select(h => (Host: h, Task: SiteLoadsAsync(h, ct))).ToList();
        await Task.WhenAll(yt.Concat(dc).Concat(own.Select(o => o.Task)));
        bool ytOk = yt.All(t => t.Result.Ok), dcOk = dc.All(t => t.Result.Ok);
        var ms = yt.Concat(dc).Concat(own.Select(o => o.Task)).Where(t => t.Result.Ok).Select(t => t.Result.Ms).DefaultIfEmpty(0).Max();
        return new StrategyResult(file, ytOk, dcOk, ms,
            own.Where(o => o.Task.Result.Ok).Select(o => o.Host).ToList(),
            own.Where(o => !o.Task.Result.Ok).Select(o => o.Host).ToList());
    }

    /// <summary>
    /// Подбор: сначала проверка без обхода, затем каждая стратегия по очереди (запуск, проверка, остановка).
    /// Нужны права администратора: без них каждая смена стратегии спрашивала бы UAC. После подбора возвращается
    /// то, что было до него (обход работал или нет, прежняя стратегия). Результаты: лучшие первыми.
    /// </summary>
    public async Task<List<StrategyResult>> PickAsync(IProgress<string> progress, CancellationToken ct, IEnumerable<string>? sites = null)
    {
        // Весь подбор под общей блокировкой запуска winws: выключение из трея или режим посреди подбора убивали его
        // winws, подбор записывал стратегии как неработающие, а две копии winws не уживались (аудит T-06).
        // Действия, пришедшие во время подбора, ждут его конца
        return await _winws.RunAsync(async () =>
        {
            Picking = true;
            try { return await PickCoreAsync(progress, ct, sites); }
            finally { Picking = false; }
        });
    }

    /// <summary>Идет подбор стратегии: трей и главное окно не включают и не выключают обход, а просят подождать.</summary>
    public bool Picking { get; private set; }

    private async Task<List<StrategyResult>> PickCoreAsync(IProgress<string> progress, CancellationToken ct, IEnumerable<string>? sites)
    {
        // Кроме YouTube и Discord проверяются ваши сайты из «Сайты для обхода» (не больше восьми)
        var targets = (sites ?? UserDomains()).Select(Dnex.Services.SplitDns.Clean).Where(d => d.Length > 0).Distinct().Take(MaxPickSites).ToList();
        if (!DnsSwitcher.IsAdmin()) throw new ToolException("Для подбора нужны права администратора: перезапустите CHIMERION с ними");
        if (!IsInstalled) throw NotInstalled();
        if (IsRunning() && !State.Enabled)
            throw new ToolException("winws.exe уже запущен другой программой или вручную. Закройте его, чтобы CHIMERION могла проверять стратегии");
        EnsureNoForeignService();

        var wasRunning = IsRunning();
        var results = new List<StrategyResult>();
        try
        {
            if (wasRunning) { progress.Report("Останавливаю обход…"); KillWinws(); }
            progress.Report("Проверяю без обхода…");
            results.Add(await MeasureAsync(null, ct, targets));
            var list = Strategies();
            for (int i = 0; i < list.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                progress.Report($"Проверяю {StrategyTitle(list[i])} ({i + 1} из {list.Count})…");
                try
                {
                    await LaunchAsync(list[i], State.Games);
                    await Task.Delay(1000, ct); // обходу нужно мгновение, чтобы встать на пакеты
                    results.Add(await MeasureAsync(list[i], ct, targets));
                }
                catch (ToolException) { results.Add(new StrategyResult(list[i], false, false, 0, Array.Empty<string>(), targets)); }
                finally { KillWinws(); }
            }
        }
        finally
        {
            KillWinws();
            if (wasRunning)
            {
                progress.Report("Возвращаю прежнюю стратегию…");
                try { await LaunchAsync(IsStrategyName(State.Strategy) ? State.Strategy! : DefaultStrategy, State.Games); } catch (ToolException) { }
            }
        }
        return Rank(results);
    }

    /// <summary>Лучшие первыми: больше открытых сервисов, при равенстве быстрее. «Без обхода» остается в списке для сравнения.</summary>
    public static List<StrategyResult> Rank(IEnumerable<StrategyResult> results) =>
        results.OrderByDescending(r => r.Score).ThenBy(r => r.Score == 0 ? long.MaxValue : r.Ms).ThenBy(r => r.File == null ? 0 : 1).ToList();

    private static void KillWinws()
    {
        Kill(Process.GetProcessesByName("winws"));
    }

    public override Task StopAsync() => _winws.RunAsync(StopCoreAsync);

    private async Task StopCoreAsync()
    {
        if (!IsRunning()) return;
        // Без прав: остановка заданием Планировщика, без вопроса Windows (см. ZapretTask)
        if (!DnsSwitcher.IsAdmin() && await ZapretTask.ReadyAsync() && await ZapretTask.RunAsync(ZapretTask.StopName))
        {
            for (int i = 0; i < 32 && IsRunning(); i++) await Task.Delay(250);
            if (!IsRunning()) return;
        }
        // Драйвер WinDivert тоже останавливаем: иначе при обновлении его файл занят
        await DnsSwitcher.RunPsAsync(
            "Get-Process winws -ErrorAction SilentlyContinue | Stop-Process -Force; Start-Sleep -Milliseconds 500; " +
            "& \"$env:SystemRoot\\System32\\sc.exe\" stop WinDivert | Out-Null", elevated: true);
        if (IsRunning()) throw new ToolException("winws.exe не остановился: права администратора не выданы");
    }

    /// <summary>
    /// Ставит архив: распаковка во временную папку, затем замена папки zapret. Свои списки пользователя
    /// (lists\*-user.txt) переносятся в новую версию.
    /// </summary>
    protected override async Task PlaceAsync(string file, IProgress<string> progress, CancellationToken ct)
    {
        var temp = Path.Combine(Path.GetTempPath(), "CHIMERION-tools", "zapret-" + Guid.NewGuid().ToString("N"));
        try
        {
            await Task.Run(() => ZipFile.ExtractToDirectory(file, temp), ct);
            // В архиве одна папка верхнего уровня (zapret-discord-youtube-1.10.4), внутри bin, lists и стратегии
            var root = Directory.GetDirectories(temp).FirstOrDefault(d => Directory.Exists(Path.Combine(d, "bin")))
                       ?? (Directory.Exists(Path.Combine(temp, "bin")) ? temp : throw new ToolException("В архиве нет папки bin: сборка не похожа на zapret"));

            var keep = new Dictionary<string, byte[]>();
            if (Directory.Exists(Lists))
                foreach (var f in Directory.GetFiles(Lists, "*-user.txt"))
                    keep[Path.GetFileName(f)] = await File.ReadAllBytesAsync(f, ct);

            // Свои списки кладутся в новую версию до замены, а замена идет переименованием: сначала новая папка
            // рядом, потом прежняя отодвигается, новая встает на место. Если что-то не удалось, прежняя
            // возвращается. Раньше прежняя папка удалялась до копирования, и сбой оставлял без zapret и без списков
            Directory.CreateDirectory(Path.GetDirectoryName(Dir)!);
            await Task.Run(() => SwapIn(root, Dir, keep), ct);
            // Антивирус часто удаляет winws.exe и WinDivert сразу после распаковки. Раньше установка считалась удачной,
            // а запуск писал «zapret не установлен», и каждое нажатие качало zapret заново (обращение 9, 04.12.2026)
            if (MissingCore(Bin) is { Count: > 0 } missing) throw new ToolException(AntivirusRemoved(missing));
        }
        finally { try { Directory.Delete(temp, recursive: true); } catch (Exception) { } }
    }

    /// <summary>Файлы, без которых обход не запустится: программа winws и драйвер WinDivert.</summary>
    internal static readonly string[] CoreFiles = { "winws.exe", "WinDivert.dll", "WinDivert64.sys" };

    /// <summary>Каких главных файлов нет в папке bin.</summary>
    internal static List<string> MissingCore(string bin) =>
        CoreFiles.Where(f => !File.Exists(Path.Combine(bin, f))).ToList();

    internal static string AntivirusRemoved(IEnumerable<string> missing) =>
        $"Антивирус удалил файлы zapret ({string.Join(", ", missing)}) сразу после установки. " +
        $"Добавьте папку {Dir} в исключения антивируса и включите снова";

    /// <summary>
    /// zapret не запускается, потому что нет winws.exe. Если папка bin есть, а остальные файлы на месте, zapret уже
    /// ставился, и файл, скорее всего, удалил антивирус: так и пишем. Иначе прежнее «zapret не установлен».
    /// </summary>
    private static ToolException NotInstalled() =>
        Directory.Exists(Bin) && Directory.EnumerateFileSystemEntries(Bin).Any()
            ? new ToolException(AntivirusRemoved(MissingCore(Bin)))
            : new ToolException("zapret не установлен");

    /// <summary>Ставит папку from на место target. Свои списки (keep) записываются в новую копию заранее.</summary>
    internal static void SwapIn(string from, string target, IReadOnlyDictionary<string, byte[]> keep)
    {
        var fresh = target + ".new";
        var old = target + ".old";
        try
        {
            if (Directory.Exists(fresh)) Directory.Delete(fresh, recursive: true);
            if (Directory.Exists(old)) Directory.Delete(old, recursive: true); // остаток прошлой неудачной попытки
            CopyDir(from, fresh);
            var lists = Path.Combine(fresh, "lists");
            Directory.CreateDirectory(lists);
            foreach (var (name, data) in keep) File.WriteAllBytes(Path.Combine(lists, name), data);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            try { Directory.Delete(fresh, recursive: true); } catch (Exception) { }
            throw new ToolException("Не удалось подготовить новые файлы zapret: " + e.Message + ". Установленная версия не тронута");
        }
        bool moved = false;
        try
        {
            if (Directory.Exists(target)) { Directory.Move(target, old); moved = true; }
            Directory.Move(fresh, target);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            if (moved && !Directory.Exists(target)) try { Directory.Move(old, target); } catch (Exception) { }
            try { Directory.Delete(fresh, recursive: true); } catch (Exception) { }
            throw e is UnauthorizedAccessException
                ? new ToolException($"Нет прав на папку {target}. Скорее всего, прошлую версию ставила CHIMERION с правами администратора: запустите CHIMERION от администратора и повторите")
                : new ToolException("Не удалось заменить файлы zapret: " + e.Message + ". Установленная версия не тронута");
        }
        try { if (Directory.Exists(old)) Directory.Delete(old, recursive: true); } catch (Exception) { } // занятый драйвер удалится в следующий раз
    }

    private static void CopyDir(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var f in Directory.GetFiles(from)) File.Copy(f, Path.Combine(to, Path.GetFileName(f)), overwrite: true);
        foreach (var d in Directory.GetDirectories(from)) CopyDir(d, Path.Combine(to, Path.GetFileName(d)));
    }
}
