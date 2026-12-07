using System.Diagnostics;
using System.IO;
using System.Security.Principal;
using System.Text;

namespace Dnex.Services.Tools;

/// <summary>
/// Обход zapret без запроса прав при каждом включении. Драйвер WinDivert работает только с правами администратора,
/// а CHIMERION запускается без них (и вместе с Windows тоже). Раньше каждое включение и выключение обхода и каждая
/// загрузка Windows снова спрашивали права. Теперь при первом включении Windows спрашивает один раз, и программа
/// создает два задания Планировщика с наивысшими правами: «запустить обход» и «остановить обход». Задания запускают
/// саму CHIMERION с ключом <see cref="HelperArg"/>: она только включает или выключает winws и сразу закрывается.
/// Задание запускает не программу с рабочего стола и не winws из ProgramData (туда может писать любой процесс без прав,
/// и подмена файла дала бы ему права администратора без вопроса), а их копии в Program Files\CHIMERION\helper,
/// куда пишет только администратор. Копии делаются вместе с созданием задания, когда Windows и так спрашивает права.
/// Запустить задание может текущий пользователь, а изменить его только администратор (дескриптор безопасности в XML).
/// </summary>
public static class ZapretTask
{
    public const string StartName = "CHIMERION zapret start";
    public const string StopName = "CHIMERION zapret stop";
    public const string HelperArg = "--zapret-helper";

    private static string? ExePath => Updater.CurrentExePath;

    /// <summary>Защищенная папка копий: запись только у администраторов (наследуется от Program Files).</summary>
    public static string HelperDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "CHIMERION", "helper");
    public static string HelperExe => Path.Combine(HelperDir, "CHIMERION.exe");
    public static string HelperBin => Path.Combine(HelperDir, "zapret-bin") + Path.DirectorySeparatorChar;
    /// <summary>Копия скриптов Lua сборки zapret 2.x: winws2 выполняет их с правами администратора.</summary>
    public static string HelperLua => Path.Combine(HelperDir, "zapret-lua") + Path.DirectorySeparatorChar;

    /// <summary>Эта программа запущена из защищенной копии: значит, ее запустило задание.</summary>
    public static bool IsHelperCopy => Environment.ProcessPath is { } p &&
        string.Equals(Path.GetDirectoryName(p), HelperDir.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase);

    // Запись класса, а не кортеж: Ready теперь спрашивают из фона (аудит T-09), а Nullable-структура пишется не атомарно
    private sealed record Cached(DateTime At, bool Value);
    private static volatile Cached? _ready;

    /// <summary>
    /// Оба задания есть, запускают защищенную копию, и копия winws (в сборке 2.x winws2 и скрипты Lua) совпадает с
    /// установленной (иначе после обновления zapret задание запускало бы старую версию). Ответ запоминается на минуту:
    /// schtasks медленный, а спрашивают часто.
    /// </summary>
    public static bool Ready()
    {
        if (_ready is { } r && DateTime.Now - r.At < TimeSpan.FromMinutes(1)) return r.Value;
        var exe = ZapretTool.ExeIn(ZapretTool.BinDir);
        bool value = File.Exists(HelperExe) && SameFile(Path.Combine(HelperBin, exe), Path.Combine(ZapretTool.BinDir, exe))
                     && SameLua(ZapretTool.LuaDir, HelperLua)
                     && TaskRuns(StartName, HelperExe, "start") && TaskRuns(StopName, HelperExe, "stop");
        _ready = new Cached(DateTime.Now, value);
        return value;
    }

    /// <summary>
    /// Ready вне потока окна (аудит T-09): при устаревшем ответе он дважды ждет schtasks (до 10 с каждый) и хеширует два exe.
    /// Свежий запомненный ответ возвращается сразу.
    /// </summary>
    public static Task<bool> ReadyAsync() =>
        _ready is { } r && DateTime.Now - r.At < TimeSpan.FromMinutes(1) ? Task.FromResult(r.Value) : Task.Run(Ready);

    /// <summary>Запуск задания вне потока окна: schtasks отвечает не мгновенно.</summary>
    public static Task<bool> RunAsync(string name) => Task.Run(() => Run(name));

    private static bool SameFile(string a, string b)
    {
        try
        {
            if (!File.Exists(a) || !File.Exists(b)) return false;
            using var sha = System.Security.Cryptography.SHA256.Create();
            return sha.ComputeHash(File.ReadAllBytes(a)).AsSpan().SequenceEqual(sha.ComputeHash(File.ReadAllBytes(b)));
        }
        catch (Exception) { return false; }
    }

    /// <summary>
    /// Скрипты Lua в защищенной копии те же, что в установленном zapret. У сборки 1.x папки lua нет: копия не нужна.
    /// Заодно это обновляет и копию самой CHIMERION: копию lua делает только 0.1.210 и новее, поэтому задание, созданное
    /// старой версией (она не знает winws2), со сборкой 2.x не считается готовым и пересоздается один раз вместе с
    /// копией программы. Со сборкой 1.x старая копия работает как раньше, лишнего запроса прав нет.
    /// </summary>
    internal static bool SameLua(string installed, string copy)
    {
        try
        {
            if (!Directory.Exists(installed)) return true;
            if (!Directory.Exists(copy)) return false;
            static string[] Names(string d) => Directory.GetFiles(d, "*.lua").Select(f => Path.GetFileName(f)!).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToArray();
            var a = Names(installed);
            return a.SequenceEqual(Names(copy), StringComparer.OrdinalIgnoreCase) && a.All(n => SameFile(Path.Combine(installed, n), Path.Combine(copy, n)));
        }
        catch (Exception) { return false; }
    }

    /// <summary>Файлы программы для копии: одиночный exe, а у сборки разработчика еще ее библиотеки и описания запуска.</summary>
    internal static IEnumerable<string> AppFiles(string exe)
    {
        yield return exe;
        if (!string.IsNullOrEmpty(typeof(ZapretTask).Assembly.Location) && Path.GetDirectoryName(exe) is { } dir)
            foreach (var f in Directory.GetFiles(dir))
            {
                var name = Path.GetFileName(f);
                if (name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) || name.StartsWith("CHIMERION.", StringComparison.OrdinalIgnoreCase) && name.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                    yield return f;
            }
    }

    private static bool TaskRuns(string name, string exe, string verb)
    {
        var (code, xml) = Schtasks($"/Query /TN \"{name}\" /XML");
        // Вывод schtasks приходит в кодировке консоли: кириллица в пути (папка пользователя) может исказиться.
        // Путь сравнивается по латинской части, имя файла и ключ запуска проверяются точно
        return code == 0 && Ascii(xml).Contains(Ascii(Escape(Quote(exe))), StringComparison.OrdinalIgnoreCase)
                         && xml.Contains($"{HelperArg} {verb}", StringComparison.Ordinal);
    }

    /// <summary>
    /// Создает задания (Windows спросит права один раз). Без прав администратора создается PowerShell с повышением.
    /// True, если после этого задания на месте. Отказ в правах пробрасывается как <see cref="UacDeclinedException"/>.
    /// </summary>
    public static async Task<bool> CreateAsync()
    {
        if (ExePath is not { } exe) return false;
        var user = WindowsIdentity.GetCurrent().User?.Value;
        if (user == null) return false;
        try
        {
            await DnsSwitcher.RunPsAsync(CreateScript(exe, user), elevated: true);
        }
        finally
        {
            _ready = null;
        }
        return Ready();
    }

    /// <summary>
    /// Скрипт с правами администратора: копии программы и zapret в HelperDir и два задания. XML заданий вписан в сам
    /// скрипт (его хеш сверяется перед запуском) и пишется уже с правами в HelperDir, куда у пользователя нет записи.
    /// Раньше XML лежал в папке пользователя и ждал, пока человек ответит на окно прав: его можно было подменить (аудит T-03).
    /// </summary>
    internal static string CreateScript(string exe, string user)
    {
            var schtasks = Path.Combine(Environment.SystemDirectory, "schtasks.exe");
            static string Q(string v) => DnsSwitcher.PsQuote(v);
            // schtasks читает XML задания в UTF-16 (с меткой порядка байтов, как File.WriteAllText с Encoding.Unicode)
            static string B64(string xml) => Convert.ToBase64String(Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes(xml)).ToArray());
            var start = Path.Combine(HelperDir, "zapret-start.xml");
            var stop = Path.Combine(HelperDir, "zapret-stop.xml");
            // Копии делаются в том же запросе прав: папка в Program Files, запись только у администраторов
            var copy = new StringBuilder();
            copy.Append($"$h = {Q(HelperDir)}; New-Item -ItemType Directory -Force -Path $h | Out-Null; ");
            foreach (var f in AppFiles(exe))
                copy.Append($"Copy-Item -LiteralPath {Q(f)} -Destination (Join-Path $h {Q(Path.GetFileName(f) == Path.GetFileName(exe) ? "CHIMERION.exe" : Path.GetFileName(f))}) -Force; ");
            copy.Append($"Remove-Item -LiteralPath {Q(HelperBin.TrimEnd(Path.DirectorySeparatorChar))} -Recurse -Force -ErrorAction SilentlyContinue; ");
            copy.Append($"Copy-Item -LiteralPath {Q(ZapretTool.BinDir.TrimEnd(Path.DirectorySeparatorChar))} -Destination {Q(HelperBin.TrimEnd(Path.DirectorySeparatorChar))} -Recurse -Force; ");
            // Скрипты Lua сборки 2.x: тоже в защищенную папку, у сборки 1.x их нет
            var lua = ZapretTool.LuaDir.TrimEnd(Path.DirectorySeparatorChar);
            copy.Append($"Remove-Item -LiteralPath {Q(HelperLua.TrimEnd(Path.DirectorySeparatorChar))} -Recurse -Force -ErrorAction SilentlyContinue; ");
            copy.Append($"if (Test-Path -LiteralPath {Q(lua)}) {{ Copy-Item -LiteralPath {Q(lua)} -Destination {Q(HelperLua.TrimEnd(Path.DirectorySeparatorChar))} -Recurse -Force }}; ");
            // Пути из папки пользователя: имя с апострофом не должно ломать или менять команду
            return copy +
                   $"[IO.File]::WriteAllBytes({Q(start)}, [Convert]::FromBase64String('{B64(Xml(HelperExe, "start", user))}')); " +
                   $"[IO.File]::WriteAllBytes({Q(stop)}, [Convert]::FromBase64String('{B64(Xml(HelperExe, "stop", user))}')); " +
                   $"& {Q(schtasks)} /Create /TN {Q(StartName)} /XML {Q(start)} /F | Out-Null; " +
                   $"& {Q(schtasks)} /Create /TN {Q(StopName)} /XML {Q(stop)} /F | Out-Null; " +
                   $"Remove-Item -LiteralPath {Q(start)}, {Q(stop)} -Force -ErrorAction SilentlyContinue";
    }

    /// <summary>
    /// Что осталось в системе от zapret (аудит T-08): задания с наивысшими правами и копия программы в Program Files.
    /// Переносная программа без установщика сама их не убирает, после удаления exe они так и остались бы.
    /// </summary>
    public static bool HasLeftovers() =>
        Directory.Exists(HelperDir) || Schtasks($"/Query /TN \"{StartName}\"").Code == 0 || Schtasks($"/Query /TN \"{StopName}\"").Code == 0;

    /// <summary>Есть скачанный zapret со списками (ProgramData\DNEX\zapret). Его удаление — по желанию человека.</summary>
    public static bool HasData() => Directory.Exists(ZapretTool.Dir);

    /// <summary>
    /// Убрать оба задания и HelperDir одним запросом прав, по желанию и папку zapret с данными. Обход должен быть выключен:
    /// winws из HelperBin держит свои файлы. Отказ в правах пробрасывается как <see cref="UacDeclinedException"/>.
    /// </summary>
    public static async Task RemoveAsync(bool withData)
    {
        try { await DnsSwitcher.RunPsAsync(RemoveScript(withData), elevated: true); }
        finally { _ready = null; }
    }

    internal static string RemoveScript(bool withData)
    {
        var schtasks = Path.Combine(Environment.SystemDirectory, "schtasks.exe");
        static string Q(string v) => DnsSwitcher.PsQuote(v);
        // Пустую родительскую папку тоже убираем, чужое содержимое не трогаем
        static string RemoveIfEmpty(string dir) =>
            $"$p = {Q(dir)}; if ((Test-Path -LiteralPath $p) -and -not (Get-ChildItem -LiteralPath $p -Force)) {{ Remove-Item -LiteralPath $p -Force }}; ";
        var sb = new StringBuilder();
        sb.Append($"& {Q(schtasks)} /Delete /TN {Q(StartName)} /F 2>$null | Out-Null; ");
        sb.Append($"& {Q(schtasks)} /Delete /TN {Q(StopName)} /F 2>$null | Out-Null; ");
        sb.Append($"Remove-Item -LiteralPath {Q(HelperDir)} -Recurse -Force -ErrorAction SilentlyContinue; ");
        sb.Append(RemoveIfEmpty(Path.GetDirectoryName(HelperDir)!));
        if (withData)
        {
            sb.Append($"Remove-Item -LiteralPath {Q(ZapretTool.Dir)} -Recurse -Force -ErrorAction SilentlyContinue; ");
            sb.Append(RemoveIfEmpty(Path.GetDirectoryName(ZapretTool.Dir)!));
        }
        return sb.ToString();
    }

    /// <summary>Запуск задания: права не спрашиваются, задание уже с ними. False — задание не запустилось.</summary>
    public static bool Run(string name) => Schtasks($"/Run /TN \"{name}\"").Code == 0;

    /// <summary>
    /// XML задания: запуск только по требованию (без расписания), с наивысшими правами от имени пользователя,
    /// пока он в системе. Дескриптор: администраторы и система могут все, пользователь только читать и запускать.
    /// </summary>
    internal static string Xml(string exe, string verb, string userSid)
    {
        var sddl = $"D:(A;;FA;;;BA)(A;;FA;;;SY)(A;;GRGX;;;{userSid})";
        return $"""
<?xml version="1.0" encoding="UTF-16"?>
<Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
  <RegistrationInfo>
    <Description>CHIMERION: {(verb == "start" ? "запуск" : "остановка")} обхода zapret без запроса прав</Description>
    <SecurityDescriptor>{sddl}</SecurityDescriptor>
  </RegistrationInfo>
  <Principals>
    <Principal id="Author">
      <UserId>{Escape(userSid)}</UserId>
      <LogonType>InteractiveToken</LogonType>
      <RunLevel>HighestAvailable</RunLevel>
    </Principal>
  </Principals>
  <Settings>
    <MultipleInstancesPolicy>Queue</MultipleInstancesPolicy>
    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
    <AllowHardTerminate>true</AllowHardTerminate>
    <StartWhenAvailable>false</StartWhenAvailable>
    <AllowStartOnDemand>true</AllowStartOnDemand>
    <Enabled>true</Enabled>
    <Hidden>false</Hidden>
    <ExecutionTimeLimit>PT10M</ExecutionTimeLimit>
    <Priority>7</Priority>
  </Settings>
  <Actions Context="Author">
    <Exec>
      <Command>{Escape(Quote(exe))}</Command>
      <Arguments>{HelperArg} {verb}</Arguments>
    </Exec>
  </Actions>
</Task>
""";
    }

    private static string Quote(string path) => "\"" + path + "\"";

    /// <summary>Экранирование для текста элемента XML: кавычки в пути остаются как есть, так их и выводит schtasks.</summary>
    private static string Escape(string s) => s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");

    internal static string Ascii(string s) => new(s.Where(c => c is >= ' ' and <= '~' and not '?').ToArray()); // «?» вместо нечитаемых букв в путях не бывает

    private static (int Code, string Output) Schtasks(string args)
    {
        try
        {
            var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "schtasks.exe"), args)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            };
            using var p = Process.Start(psi)!;
            var output = p.StandardOutput.ReadToEnd();
            p.WaitForExit(10_000);
            return (p.HasExited ? p.ExitCode : -1, output);
        }
        catch (Exception) { return (-1, ""); }
    }
}
