using System.Diagnostics;
using System.IO;

namespace Dnex.Services.Tools;

/// <summary>Что помнится об инструменте между запусками CHIMERION (файл tools.json).</summary>
public sealed class ToolState
{
    /// <summary>Установленная версия. Null — не установлен.</summary>
    public string? Version { get; set; }
    /// <summary>
    /// Человек сам выбрал версию старше последней («Сменить версию»): при запуске программы не напоминаем о новой,
    /// в карточке «доступна» остается. Снимается, когда ставится последняя версия.
    /// </summary>
    public bool Held { get; set; }
    /// <summary>Точный номер выпуска (тег) установленной версии: у zapret бывают 1.9.9a…1.9.9d с одним числом 1.9.9.</summary>
    public string? Tag { get; set; }
    /// <summary>Включен пользователем: CHIMERION поднимает его при своем запуске.</summary>
    public bool Enabled { get; set; }
    /// <summary>zapret: файл стратегии (general (ALT2).bat).</summary>
    public string? Strategy { get; set; }
    /// <summary>zapret: обход и для игр (порты выше 1023).</summary>
    public bool Games { get; set; }
    /// <summary>zapret: обход по списку адресов сборки (ipset-all), в том числе Cloudflare.</summary>
    public bool IpSet { get; set; }
    /// <summary>zapret: свои сайты для обхода. Null — еще не переносились из файла списка (версии до наборов).</summary>
    public List<string>? OwnSites { get; set; }
    /// <summary>zapret: включенные готовые наборы (Meta, X, Discord...) из BypassCatalog.</summary>
    public List<string> Groups { get; set; } = new();
    /// <summary>zapret: большие внешние списки доменов (RemoteLists), например весь реестр от Re:filter.</summary>
    public List<string> BigLists { get; set; } = new();
    /// <summary>zapret: откуда брать адреса для IPSet. Null — список из сборки zapret.</summary>
    public string? IpSetSource { get; set; }
    /// <summary>zapret: после подбора сразу включать лучшую стратегию (иначе пользователь выбирает сам).</summary>
    public bool AutoApplyBest { get; set; }
}

/// <summary>
/// Сторонняя программа, которую CHIMERION скачивает с GitHub, включает, выключает и обновляет.
/// Код самих программ в CHIMERION не входит: ставится их официальный релиз после проверки SHA-256.
/// </summary>
public abstract class Tool
{
    private static readonly object Gate = new();
    private static Dictionary<string, ToolState>? _states;

    public abstract string Id { get; }
    public abstract string Title { get; }
    public abstract string Repo { get; }
    public abstract string Authors { get; }

    /// <summary>Последний релиз с прошлой проверки. Null — еще не проверяли или проверка не удалась.</summary>
    public Release? Latest { get; private set; }

    public ToolState State
    {
        get
        {
            lock (Gate)
            {
                _states ??= Storage.LoadOrCreate("tools.json", () => new Dictionary<string, ToolState>());
                if (!_states.TryGetValue(Id, out var s)) _states[Id] = s = new ToolState();
                return s;
            }
        }
    }

    /// <summary>tools.json не прочитали из-за блокировки: забыть значения по умолчанию, следующий State прочтет файл.</summary>
    internal static void ForgetStates() { lock (Gate) _states = null; }

    public void SaveState()
    {
        lock (Gate) { try { if (_states != null) Storage.Save("tools.json", _states); } catch (Exception) { } }
    }

    /// <summary>
    /// Установленная версия: записанная при установке, а если записи нет (ставила старая версия CHIMERION), то
    /// узнанная по файлам самой программы, где это возможно (<see cref="DetectVersion"/>).
    /// </summary>
    public Version? InstalledVersion => State.Version is { } v && System.Version.TryParse(v, out var ver) ? ver : IsInstalled ? DetectVersion() : null;

    /// <summary>Версия по файлам установленной программы, если она там записана. По умолчанию неизвестна.</summary>
    protected virtual Version? DetectVersion() => DetectTag() is { } t ? GitHubRelease.ParseTag(t) : null;

    /// <summary>Точный номер выпуска по файлам установленной программы (с буквой, как 1.9.9d). По умолчанию неизвестен.</summary>
    protected virtual string? DetectTag() => null;

    /// <summary>
    /// Точный номер установленного выпуска: записанный при установке, иначе по файлам программы, иначе число версии.
    /// Записанный тег берется, только если он от той же версии, что и записанное число (иначе запись устарела).
    /// </summary>
    public string? InstalledTag
    {
        get
        {
            var v = InstalledVersion;
            if (v == null) return null;
            if (State.Tag is { } t && GitHubRelease.ParseTag(t) == v) return t;
            if (DetectTag() is { } d && GitHubRelease.ParseTag(d) == v) return d;
            return v.ToString();
        }
    }
    public bool UpdateAvailable => IsInstalled && Latest != null && InstalledVersion != null && Latest.Version > InstalledVersion;

    public abstract bool IsInstalled { get; }
    /// <summary>Запуск требует прав администратора (zapret: драйвер WinDivert работает с сетевыми пакетами).</summary>
    public virtual bool NeedsAdmin => false;
    public abstract bool IsRunning();
    /// <summary>Работает копия, которой управляет CHIMERION (ее и перезапускаем при обновлении).</summary>
    protected virtual bool RunningOurs() => IsRunning();
    public abstract Task StartAsync();
    public abstract Task StopAsync();
    protected abstract ReleaseAsset? PickAsset(Release r);
    /// <summary>Ставит проверенный файл релиза на место. Инструмент к этому моменту остановлен.</summary>
    protected abstract Task PlaceAsync(string file, IProgress<string> progress, CancellationToken ct);

    public async Task<Release> CheckAsync(CancellationToken ct = default)
    {
        Latest = await GitHubRelease.LatestAsync(Repo, ct);
        return Latest;
    }

    /// <summary>
    /// Установка или обновление. Обновление (уже установлено) — до последнего релиза. Первая установка — последняя
    /// версия из проверенных разработчиком (подписанный каталог), чтобы новички не получали вслепую свежую
    /// непроверенную; о более новой программа скажет как обычно. Нет проверенных или их не скачать — последняя.
    /// Если инструмент работал, он перезапускается.
    /// </summary>
    public async Task InstallAsync(IProgress<string> progress, CancellationToken ct)
    {
        Release? r = null;
        if (!IsInstalled && (await VerifiedTagsAsync(ct)).FirstOrDefault() is { } tag)
        {
            progress.Report($"Смотрю проверенную версию {tag} на GitHub…");
            try { r = await GitHubRelease.ByTagAsync(Repo, tag, ct); }
            catch (ToolException) when (!ct.IsCancellationRequested) { }
            try { await CheckAsync(ct); } catch (ToolException) when (!ct.IsCancellationRequested) { } // для «доступна …»
        }
        if (r == null) { progress.Report("Смотрю последний релиз на GitHub…"); r = await CheckAsync(ct); }
        await InstallReleaseAsync(r, progress, ct);
    }

    /// <summary>Установка выбранной человеком версии (новее или старше установленной).</summary>
    public async Task InstallVersionAsync(string tag, IProgress<string> progress, CancellationToken ct)
    {
        progress.Report($"Смотрю версию {tag} на GitHub…");
        var r = await GitHubRelease.ByTagAsync(Repo, tag, ct);
        try { await CheckAsync(ct); } catch (ToolException) when (!ct.IsCancellationRequested) { } // старше ли она последней
        await InstallReleaseAsync(r, progress, ct);
    }

    /// <summary>
    /// Стабильные выпуски с GitHub, которые можно поставить: есть файл для Windows и контрольная сумма (без нее
    /// установка не делается, у zapret так у выпусков до 1.8.0). Новые первыми.
    /// </summary>
    public async Task<IReadOnlyList<Release>> StableReleasesAsync(CancellationToken ct = default) =>
        (await GitHubRelease.StableAsync(Repo, ct)).Where(r => PickAsset(r) is { Sha256.Length: 64 }).ToList();

    /// <summary>Проверенные разработчиком версии этой программы из подписанного каталога, новые первыми.</summary>
    public async Task<IReadOnlyList<string>> VerifiedTagsAsync(CancellationToken ct = default)
    {
        Dnex.Services.BypassCatalog.Data? catalog = null;
        try { catalog = await LoadPins(ct); }
        catch (Exception) when (!ct.IsCancellationRequested) { }
        return VerifiedTags(catalog, Repo);
    }

    internal static List<string> VerifiedTags(Dnex.Services.BypassCatalog.Data? catalog, string repo) =>
        (catalog?.Tools ?? new()).Where(p => p.Repo.Equals(repo, StringComparison.OrdinalIgnoreCase) && GitHubRelease.ParseTag(p.Version) != null)
            .Select(p => p.Version).Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(t => GitHubRelease.ParseTag(t)).ToList();

    private async Task InstallReleaseAsync(Release r, IProgress<string> progress, CancellationToken ct)
    {
        var asset = PickAsset(r) ?? throw new ToolException($"В релизе {r.Tag} нет файла для Windows");
        await EnsureVettedAsync(r, asset, ct);
        var file = await GitHubRelease.DownloadVerifiedAsync(asset, progress, ct);
        var wasRunning = RunningOurs();
        if (wasRunning) { progress.Report("Останавливаю…"); await StopAsync(); }
        progress.Report("Устанавливаю…");
        try { await PlaceAsync(file, progress, ct); }
        finally { try { File.Delete(file); } catch (Exception) { } }
        State.Version = r.Version.ToString();
        State.Tag = r.Tag;
        // Старше последней известной — человек выбрал ее сам, не напоминаем при каждом запуске
        State.Held = Latest != null && r.Version < Latest.Version;
        SaveState();
        if (wasRunning) { progress.Report("Запускаю…"); await StartAsync(); }
    }

    /// <summary>
    /// Вопрос человеку, ставить ли версию, которой нет в проверенных (аудит T-13). Задает главное окно; без него
    /// (тесты, фоновые копии) непроверенная версия не ставится.
    /// </summary>
    public static Func<Tool, Release, Task<bool>>? ConfirmUnverified;

    /// <summary>Подписанный каталог с проверенными версиями. Подменяется в тестах.</summary>
    internal static Func<CancellationToken, Task<Dnex.Services.BypassCatalog.Data?>> LoadPins = ct => Dnex.Services.BypassCatalog.LoadAsync(ct);

    /// <summary>
    /// Аудит T-13: раньше файл сверялся только с суммой, которую дает GitHub. Если аккаунт автора или релиз взломают,
    /// подмена поставилась бы и zapret запустился бы с правами администратора. Теперь версия и сумма сверяются со
    /// списком проверенных в подписанном каталоге (bypass.json, поле tools). Та же версия с другой суммой — отказ;
    /// версии в списке нет — только после явного согласия человека.
    /// </summary>
    internal async Task EnsureVettedAsync(Release r, ReleaseAsset asset, CancellationToken ct)
    {
        Dnex.Services.BypassCatalog.Data? catalog = null;
        try { catalog = await LoadPins(ct); }
        catch (Exception) when (!ct.IsCancellationRequested) { }
        static string Hex(string? s) => (s ?? "").Replace("sha256:", "", StringComparison.OrdinalIgnoreCase).Trim();
        var pin = catalog?.Tools.FirstOrDefault(p => p.Repo.Equals(Repo, StringComparison.OrdinalIgnoreCase)
                                                     && p.Version == r.Tag && p.Asset.Equals(asset.Name, StringComparison.OrdinalIgnoreCase));
        if (pin != null)
        {
            if (Hex(pin.Sha256).Equals(Hex(asset.Sha256), StringComparison.OrdinalIgnoreCase)) return;
            throw new ToolException($"Файл {asset.Name} версии {r.Tag} на GitHub отличается от проверенного разработчиком CHIMERION. Установка отменена: возможно, релиз подменили");
        }
        if (ConfirmUnverified is not { } ask || !await ask(this, r))
            throw new ToolException($"Версия {r.Tag} еще не проверена разработчиком CHIMERION, установка отменена");
    }

    /// <summary>Включить по кнопке: установить, если еще нет, и запустить. Запоминается для следующих запусков CHIMERION.</summary>
    public async Task EnableAsync(IProgress<string> progress, CancellationToken ct)
    {
        if (!IsInstalled) await InstallAsync(progress, ct);
        progress.Report("Запускаю…");
        await StartAsync();
        State.Enabled = true;
        SaveState();
    }

    public async Task DisableAsync()
    {
        await StopAsync();
        State.Enabled = false;
        SaveState();
    }

    protected static void Kill(IEnumerable<Process> processes)
    {
        foreach (var p in processes)
            using (p)
                try { p.Kill(entireProcessTree: true); p.WaitForExit(3000); } catch (Exception) { }
    }
}
