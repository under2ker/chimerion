using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using Dnex.Services;

namespace Dnex.Tests;

/// <summary>Поддельный GitHub: адрес → ответ. Адреса без ответа дают 404, а Offline имитирует отсутствие сети.</summary>
public sealed class FakeGitHub : HttpMessageHandler
{
    public Dictionary<string, byte[]> Files { get; } = new();
    public bool Offline { get; set; }
    /// <summary>Адреса, которые «режет провайдер»: запрос к ним падает, как при блокировке.</summary>
    public Func<string, bool> Blocked { get; set; } = _ => false;
    public List<string> Requested { get; } = new();

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var url = request.RequestUri!.ToString();
        lock (Requested) Requested.Add(url);
        if (Offline || Blocked(url)) throw new HttpRequestException("Этот хост неизвестен", new System.Net.Sockets.SocketException(11001));
        return Task.FromResult(Files.TryGetValue(url, out var body)
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) }
            : new HttpResponseMessage(HttpStatusCode.NotFound));
    }
}

/// <summary>
/// Установка обновления целиком, как в программе: сумма, архив, подпись, распаковка, замена exe, откат. Сеть,
/// путь к exe, ключ подписи и запуск процесса подменены; exe лежит во временной папке.
/// </summary>
[Collection("scenarios")]
public sealed class UpdateScenarioTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"chimerion-upd-{Guid.NewGuid():N}");
    private readonly FakeGitHub _gh = new();
    private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private readonly List<ProcessStartInfo> _launched = new();
    private static readonly Version V = UpdateChecker.CurrentVersion; // в архиве CHIMERION.dll этой сборки: версия совпадает
    private static readonly byte[] OldExe = "старая версия"u8.ToArray();
    private static readonly byte[] NewExe = File.ReadAllBytes(typeof(Updater).Assembly.Location);

    public UpdateScenarioTests()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "app"));
        Updater.Http = new HttpClient(_gh);
        Updater.TrustedKey = Convert.ToBase64String(_key.ExportSubjectPublicKeyInfo());
        Updater.Launch = psi => _launched.Add(psi);
        Updater.TempDirOverride = Path.Combine(_dir, "tmp");
        UseExe("CHIMERION.exe");
        File.Delete(Storage.PathOf("update-pending.json"));
        if (Directory.Exists(Storage.PathOf("backup"))) Directory.Delete(Storage.PathOf("backup"), true);
        // Ярлыки ищутся только во временной папке теста, а не на настоящем рабочем столе
        _links = Directory.CreateDirectory(Path.Combine(_dir, "links")).FullName;
        Shortcuts.Folders = () => new[] { _links };
        HotfixChannel.BaseUrl = ""; // настоящий бакет тестам не нужен, сценарии с R2 включают свой адрес
        HotfixChannel.MirrorUrls = Array.Empty<string>(); // и настоящее зеркало тоже
    }

    private static readonly string RealHotfixBase = HotfixChannel.BaseUrl;
    private static readonly string[] RealMirrors = HotfixChannel.MirrorUrls;

    private readonly string _links;
    private static readonly Func<IEnumerable<string>> DefaultFolders = Shortcuts.Folders;
    private string Backup => Storage.PathOf(Path.Combine("backup", "previous.exe"));

    public void Dispose()
    {
        Updater.Http = new HttpClient();
        Updater.TrustedKey = Updater.PublicKey;
        Updater.Launch = psi => Process.Start(psi)?.Dispose();
        Updater.TempDirOverride = null;
        Updater.ExePathOverride = null;
        Shortcuts.Folders = DefaultFolders;
        HotfixChannel.BaseUrl = RealHotfixBase;
        HotfixChannel.MirrorUrls = RealMirrors;
        File.Delete(Storage.PathOf("update-pending.json"));
        if (Directory.Exists(Storage.PathOf("backup"))) Directory.Delete(Storage.PathOf("backup"), true);
        _key.Dispose();
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private string Exe => Updater.ExePathOverride!;
    private string Side(string suffix) => Path.Combine(Path.GetDirectoryName(Exe)!, Path.GetFileNameWithoutExtension(Exe) + suffix);

    private void UseExe(string name)
    {
        Updater.ExePathOverride = Path.Combine(_dir, "app", name);
        File.WriteAllBytes(Updater.ExePathOverride, OldExe);
    }

    private static byte[] Zip(string entry, byte[] content)
    {
        using var ms = new MemoryStream();
        using (var z = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        using (var s = z.CreateEntry(entry).Open()) s.Write(content);
        return ms.ToArray();
    }

    /// <summary>Релиз как у release.ps1: архив CHIMERION, подпись и файл сумм. legacyOnly — релиз до переименования (только DNEX).</summary>
    private void Publish(byte[]? chimerionZip = null, byte[]? dnexZip = null, bool legacyOnly = false, ECDsa? signer = null, string? sumsOverride = null)
    {
        var sums = "";
        void Put(bool legacy, byte[] zip)
        {
            _gh.Files[Updater.ZipUrl(V, legacy)] = zip;
            _gh.Files[Updater.SigUrl(V, legacy)] = System.Text.Encoding.ASCII.GetBytes(Convert.ToBase64String((signer ?? _key).SignData(zip, HashAlgorithmName.SHA256)));
            sums += $"{Convert.ToHexString(SHA256.HashData(zip))}  {Updater.ZipName(V, legacy)}\n";
        }
        if (legacyOnly) Put(true, dnexZip ?? Zip("DNEX.exe", NewExe));
        else Put(false, chimerionZip ?? Zip("CHIMERION.exe", NewExe));
        _gh.Files[Updater.ShaUrl(V)] = System.Text.Encoding.ASCII.GetBytes(sumsOverride ?? sums);
    }

    private Task Install() => Updater.InstallAsync(V, new Progress<(double?, string)>(), CancellationToken.None);

    private void AssertUntouched()
    {
        Assert.Equal(OldExe, File.ReadAllBytes(Exe));
        Assert.False(File.Exists(Side(".new.exe")));
        Assert.False(File.Exists(Side(".bad.exe")));
        Assert.False(File.Exists(Storage.PathOf("update-pending.json")));
    }

    [Fact]
    public async Task Good_release_replaces_exe_and_keeps_old_for_rollback()
    {
        Publish();
        await Install();
        Assert.Equal(NewExe, File.ReadAllBytes(Exe));
        Assert.Equal(OldExe, File.ReadAllBytes(Backup));           // прежняя версия в папке данных, не рядом с программой
        Assert.True(File.GetAttributes(Side(".bad.exe")).HasFlag(FileAttributes.Hidden)); // запущенный файл отложен скрытым
        Assert.Single(Directory.GetFiles(Path.Combine(_dir, "app")), f => !File.GetAttributes(f).HasFlag(FileAttributes.Hidden));
        Assert.True(File.Exists(Storage.PathOf("update-pending.json")));
    }

    [Fact]
    public async Task Corrupted_archive_is_not_installed()
    {
        // Сумма и подпись честно посчитаны от битого файла: ловит именно распаковка
        var broken = Zip("CHIMERION.exe", NewExe)[..2000];
        Publish(chimerionZip: broken);
        var e = await Assert.ThrowsAsync<UpdateException>(Install);
        Assert.Contains("поврежден", e.Message);
        AssertUntouched();
    }

    [Fact]
    public async Task Sha256_mismatch_without_author_signature_is_not_installed()
    {
        using var stranger = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Publish(signer: stranger, sumsOverride: new string('A', 64) + "  " + Updater.ZipName(V) + "\n");
        var e = await Assert.ThrowsAsync<UpdateException>(Install);
        Assert.Contains("Контрольная сумма архива не совпала", e.Message);
        AssertUntouched();
    }

    [Fact]
    public async Task Stale_sum_does_not_block_an_archive_signed_by_the_author()
    {
        // Аудит U-11: сумма — неподписанная подсказка, ее могло отдать устаревшее зеркало. Решает подпись
        Publish(sumsOverride: new string('A', 64) + "  " + Updater.ZipName(V) + "\n");
        await Install();
        Assert.Equal(NewExe, File.ReadAllBytes(Exe));
    }

    [Fact]
    public async Task Bad_signature_on_one_address_does_not_block_the_right_one_on_the_next()
    {
        // Аудит U-11: раньше бралась подпись с первого ответившего адреса, и обновление останавливалось
        Publish();
        using var stranger = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var zip = _gh.Files[Updater.ZipUrl(V)];
        var good = _gh.Files[Updater.SigUrl(V)];
        _gh.Files[Updater.SigUrl(V)] = System.Text.Encoding.ASCII.GetBytes(Convert.ToBase64String(stranger.SignData(zip, HashAlgorithmName.SHA256)));
        _gh.Files[GitHubMirrors.ReleaseProxies[0] + Updater.SigUrl(V)] = good;
        await Install();
        Assert.Equal(NewExe, File.ReadAllBytes(Exe));
    }

    [Fact]
    public async Task Wrong_signature_is_not_installed()
    {
        using var stranger = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Publish(signer: stranger); // сумма верная, но подписал не автор: подмена релиза целиком
        var e = await Assert.ThrowsAsync<UpdateException>(Install);
        Assert.Contains("Подпись архива не прошла проверку", e.Message);
        AssertUntouched();
    }

    [Fact]
    public async Task Archive_with_other_version_is_not_installed()
    {
        var other = File.ReadAllBytes(typeof(FactAttribute).Assembly.Location); // xunit: версия не совпадает
        Publish(chimerionZip: Zip("CHIMERION.exe", other));
        var e = await Assert.ThrowsAsync<UpdateException>(Install);
        Assert.Contains("другой версии", e.Message);
        AssertUntouched();
    }

    [Fact]
    public async Task GitHub_unavailable_changes_nothing()
    {
        Publish();
        _gh.Offline = true;
        var e = await Assert.ThrowsAsync<UpdateException>(Install);
        Assert.Contains("нет соединения", e.Message);
        AssertUntouched();
    }

    [Fact]
    public async Task Update_check_reports_failure_when_GitHub_is_unavailable()
    {
        var (http, web, cdn) = (UpdateChecker.Http, UpdateChecker.Web, UpdateChecker.Cdn);
        UpdateChecker.Http = new HttpClient(new FakeGitHub { Offline = true });
        UpdateChecker.Web = new HttpClient(new FakeGitHub { Offline = true });
        UpdateChecker.Cdn = new HttpClient(new FakeGitHub { Offline = true });
        try
        {
            var r = await UpdateChecker.CheckDetailedAsync();
            Assert.Equal(UpdateStatus.Failed, r.Status);
            Assert.False(string.IsNullOrWhiteSpace(r.Reason));
        }
        finally { (UpdateChecker.Http, UpdateChecker.Web, UpdateChecker.Cdn) = (http, web, cdn); }
    }

    /// <summary>Файлы релиза доступны только через прокси-зеркало: прямой github.com «заблокирован».</summary>
    private void MirrorOnly()
    {
        foreach (var (url, body) in _gh.Files.ToList()) _gh.Files[GitHubMirrors.ReleaseProxies[1] + url] = body;
        _gh.Blocked = u => u.StartsWith("https://github.com/") || u.StartsWith(GitHubMirrors.ReleaseProxies[0]);
    }

    [Fact]
    public async Task Update_installs_through_mirror_when_GitHub_is_blocked()
    {
        Publish();
        MirrorOnly();
        await Install();
        Assert.Equal(NewExe, File.ReadAllBytes(Exe));
        Assert.Contains(_gh.Requested, u => u.StartsWith(GitHubMirrors.ReleaseProxies[1]));
    }

    [Fact]
    public async Task Mirror_cannot_slip_in_a_forged_archive()
    {
        // Зеркало подменило архив и подогнало под него файл сумм: не пропускает подпись автора
        Publish();
        MirrorOnly();
        var forged = Zip("CHIMERION.exe", NewExe.Concat(new byte[] { 1, 2, 3 }).ToArray());
        var proxy = GitHubMirrors.ReleaseProxies[1];
        _gh.Files[proxy + Updater.ZipUrl(V)] = forged;
        _gh.Files[proxy + Updater.ShaUrl(V)] = System.Text.Encoding.ASCII.GetBytes(
            $"{Convert.ToHexString(SHA256.HashData(forged))}  {Updater.ZipName(V)}\n");
        var e = await Assert.ThrowsAsync<UpdateException>(Install);
        Assert.Contains("Подпись архива не прошла проверку", e.Message);
        AssertUntouched();
    }

    [Fact]
    public async Task Broken_mirror_is_skipped_for_the_next_one()
    {
        // Первое зеркало отдает свою страницу вместо архива, второе исправное
        Publish();
        foreach (var (url, body) in _gh.Files.ToList())
        {
            _gh.Files[GitHubMirrors.ReleaseProxies[0] + url] = url.EndsWith(".zip") ? "<html>ошибка прокси</html>"u8.ToArray() : body;
            _gh.Files[GitHubMirrors.ReleaseProxies[1] + url] = body;
        }
        _gh.Blocked = u => u.StartsWith("https://github.com/");
        await Install();
        Assert.Equal(NewExe, File.ReadAllBytes(Exe));
    }

    [Fact]
    public async Task Update_check_falls_back_to_jsdelivr_versions()
    {
        var (http, web, cdn) = (UpdateChecker.Http, UpdateChecker.Web, UpdateChecker.Cdn);
        var cdnFake = new FakeGitHub();
        var next = new Version(V.Major, V.Minor, V.Build + 1);
        cdnFake.Files[$"https://data.jsdelivr.com/v1/packages/gh/{UpdateChecker.Repo}"] = System.Text.Encoding.UTF8.GetBytes(
            $"{{\"type\":\"gh\",\"versions\":[{{\"version\":\"{V.ToString(3)}\"}},{{\"version\":\"{next.ToString(3)}\"}},{{\"version\":\"0.1.2\"}}]}}");
        UpdateChecker.Http = new HttpClient(new FakeGitHub { Offline = true });
        UpdateChecker.Web = new HttpClient(new FakeGitHub { Offline = true });
        UpdateChecker.Cdn = new HttpClient(cdnFake);
        // У настоящего релиза есть подпись: ее находят через зеркала (аудит U-13, версия без подписи не предлагается)
        _gh.Files[GitHubMirrors.ReleaseProxies[0] + Updater.SigUrl(next)] = "AQID"u8.ToArray();
        try
        {
            var r = await UpdateChecker.CheckDetailedAsync();
            Assert.Equal(UpdateStatus.Available, r.Status);
            Assert.Equal(next, r.Latest);
        }
        finally { (UpdateChecker.Http, UpdateChecker.Web, UpdateChecker.Cdn) = (http, web, cdn); }
    }

    [Fact]
    public void Raw_github_files_map_to_jsdelivr()
    {
        var urls = GitHubMirrors.RawUrls("https://raw.githubusercontent.com/under2ker/chimerion/main/catalog/servers.json").ToList();
        Assert.Equal("https://cdn.jsdelivr.net/gh/under2ker/chimerion@main/catalog/servers.json", urls[1]);
        Assert.Equal(new[] { "https://example.com/x" }, GitHubMirrors.RawUrls("https://example.com/x"));
        Assert.Equal(4, GitHubMirrors.ReleaseUrls("https://github.com/a/b/releases/download/v1/x.zip").Count());
    }

    [Fact]
    public async Task Signed_list_comes_from_jsdelivr_when_raw_github_is_blocked()
    {
        var fake = new FakeGitHub { Blocked = u => u.StartsWith("https://raw.githubusercontent.com/") };
        fake.Files["https://cdn.jsdelivr.net/gh/under2ker/chimerion@main/catalog/x.json"] = "{\"ok\":1}"u8.ToArray();
        fake.Files["https://cdn.jsdelivr.net/gh/under2ker/chimerion@main/catalog/x.json.sig"] = "SIG"u8.ToArray();
        var got = await GitHubMirrors.SignedRawAsync(new HttpClient(fake), "https://raw.githubusercontent.com/under2ker/chimerion/main/catalog/x.json",
            (b, sig) => sig == "SIG", CancellationToken.None);
        Assert.Equal(("{\"ok\":1}", "SIG"), got);
    }

    /// <summary>Отчет о ходе, который «обрывает» установку на нужном этапе: исключение вместо перехода к следующему шагу.</summary>
    private sealed class BreakAt(string stage) : IProgress<(double? Part, string Stage)>
    {
        public void Report((double? Part, string Stage) v) { if (v.Stage.StartsWith(stage, StringComparison.Ordinal)) throw new IOException("обрыв на шаге: " + stage); }
    }

    [Theory]
    [InlineData("Получаю контрольную сумму")]
    [InlineData("Скачиваю")]
    [InlineData("Проверяю архив")]
    [InlineData("Проверяю подпись")]
    [InlineData("Устанавливаю")]
    public async Task Interruption_at_each_stage_leaves_the_program_untouched(string stage)
    {
        Publish();
        // Обрыв при скачивании сообщается как «не удалось скачать» (пробуется следующее зеркало), на остальных шагах как сбой шага
        await Assert.ThrowsAnyAsync<Exception>(() => Updater.InstallAsync(V, new BreakAt(stage), CancellationToken.None));
        AssertUntouched(); // прежний exe на месте, ни .new.exe, ни .bad.exe, ни отметки об обновлении
        // Повторная установка после обрыва проходит чисто
        await Install();
        Assert.Equal(NewExe, File.ReadAllBytes(Exe));
    }

    [Fact]
    public async Task Cancellation_during_download_changes_nothing()
    {
        Publish();
        using var cts = new CancellationTokenSource();
        var progress = new CancelOnDownload(cts);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Updater.InstallAsync(V, progress, cts.Token));
        AssertUntouched();
    }

    private sealed class CancelOnDownload(CancellationTokenSource cts) : IProgress<(double? Part, string Stage)>
    {
        public void Report((double? Part, string Stage) v) { if (v.Stage.StartsWith("Скачиваю", StringComparison.Ordinal)) cts.Cancel(); }
    }

    [Fact]
    public async Task Failure_while_saving_the_backup_changes_nothing()
    {
        Publish();
        // На месте папки резервных копий лежит файл: создать ее нельзя, замена должна остановиться до перемещения exe
        var backup = Storage.PathOf("backup");
        if (Directory.Exists(backup)) Directory.Delete(backup, true);
        File.WriteAllText(backup, "занято");
        try
        {
            var e = await Assert.ThrowsAsync<UpdateException>(Install);
            Assert.Contains("Не удалось заменить файл программы", e.Message);
            AssertUntouched();
        }
        finally { File.Delete(backup); }
    }

    [Fact]
    public async Task Something_that_is_not_a_program_is_never_put_in_place_of_the_exe()
    {
        // Подпись и сумма верны (автор подписал), но внутри не exe: целостность проверяется отдельно
        Publish(chimerionZip: Zip("CHIMERION.exe", "это не программа Windows"u8.ToArray()));
        var e = await Assert.ThrowsAsync<UpdateException>(Install);
        Assert.Contains("не похож на программу Windows", e.Message);
        AssertUntouched();
    }

    [Fact]
    public async Task Pending_mark_survives_so_that_a_dead_new_version_rolls_back()
    {
        Publish();
        await Install();
        // Новая версия «не запускается»: три запуска без подтверждения возвращают прежнюю даже после обрыва посреди обновления
        var pending = System.Text.Json.JsonSerializer.Deserialize<Updater.Pending>(File.ReadAllText(Storage.PathOf("update-pending.json")))!;
        Assert.Equal(V.ToString(3), pending.To);
        Assert.Equal(Exe, pending.OldPath);
        Assert.Equal(OldExe, File.ReadAllBytes(Backup));
    }

    [Fact]
    public void Leftovers_of_an_interrupted_update_are_cleaned_on_next_start()
    {
        // Процесс оборвался после распаковки: рядом .new.exe, а отметка относится к версии, которой не стало
        File.WriteAllBytes(Side(".new.exe"), new byte[] { 1, 2, 3 });
        File.WriteAllText(Storage.PathOf("update-pending.json"),
            System.Text.Json.JsonSerializer.Serialize(new Updater.Pending { From = "0.0.1", To = "9.9.9", OldPath = Exe }));
        Assert.False(Updater.OnStartup());
        Assert.False(File.Exists(Side(".new.exe")));
        Assert.False(File.Exists(Storage.PathOf("update-pending.json")));
        Assert.Equal(OldExe, File.ReadAllBytes(Exe));
    }

    [Fact]
    public async Task Locked_exe_is_not_replaced()
    {
        Publish();
        // Файл открыт без права удаления (антивирус, второй процесс): переименовать его нельзя
        using (new FileStream(Exe, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var e = await Assert.ThrowsAsync<UpdateException>(Install);
            Assert.Contains("Не удалось заменить файл программы", e.Message);
        }
        AssertUntouched();
    }

    private void PendingFor(string? oldPath) => File.WriteAllText(Storage.PathOf("update-pending.json"),
        System.Text.Json.JsonSerializer.Serialize(new Updater.Pending { From = "0.1.20", To = V.ToString(3), OldPath = oldPath }));

    [Fact]
    public void Interrupted_swap_is_finished_by_any_copy()
    {
        // Аудит U-14: свет выключили между шагами замены — CHIMERION.exe нет, рядом новая версия.
        // Человек запускает копию из папки данных (backup\previous.exe): она доделывает замену и запускает программу
        var target = Exe;
        var fresh = Side(".new.exe");
        File.Delete(target);
        File.WriteAllBytes(fresh, NewExe);
        File.WriteAllText(Storage.PathOf("update-pending.json"), System.Text.Json.JsonSerializer.Serialize(
            new Updater.Pending { From = "0.1.20", To = V.ToString(3), OldPath = target, Target = target, NewFile = fresh }));
        Directory.CreateDirectory(Path.GetDirectoryName(Backup)!);
        File.WriteAllBytes(Backup, OldExe);
        Updater.ExePathOverride = Backup;
        Assert.True(Updater.OnStartup());
        Assert.Equal(NewExe, File.ReadAllBytes(target));
        Assert.False(File.Exists(fresh));
        var started = Assert.Single(_launched);
        Assert.Equal((target, Updater.AfterUpdateArg), (started.FileName, started.Arguments));
        Assert.True(File.Exists(Storage.PathOf("update-pending.json"))); // проверка новой версии продолжается
    }

    [Fact]
    public void Interrupted_swap_without_new_file_returns_the_old_one()
    {
        var target = Exe;
        File.Move(target, Side(".bad.exe"));
        File.WriteAllText(Storage.PathOf("update-pending.json"), System.Text.Json.JsonSerializer.Serialize(
            new Updater.Pending { From = "0.1.20", To = V.ToString(3), OldPath = target, Target = target, NewFile = Side(".new.exe") }));
        Directory.CreateDirectory(Path.GetDirectoryName(Backup)!);
        File.WriteAllBytes(Backup, OldExe);
        Updater.ExePathOverride = Backup;
        Assert.True(Updater.OnStartup());
        Assert.Equal(OldExe, File.ReadAllBytes(target));
        Assert.Equal(target, Assert.Single(_launched).FileName);
        Assert.False(File.Exists(Storage.PathOf("update-pending.json")));
    }

    [Fact]
    public async Task Rollback_returns_settings_saved_before_the_update()
    {
        // Аудит U-15: новая версия могла переделать settings.json и servers.json, откат возвращает и их
        var files = Updater.DataFiles.Select(Storage.PathOf).ToArray();
        var keep = files.Select(f => File.Exists(f) ? File.ReadAllBytes(f) : null).ToArray();
        try
        {
            foreach (var f in files) File.WriteAllText(f, "{\"было\":1}");
            Publish();
            await Install();
            foreach (var f in files) File.WriteAllText(f, "{\"стало\":2}");
            for (int i = 1; i <= 3; i++) Assert.False(Updater.OnStartup());
            Assert.True(Updater.OnStartup());
            foreach (var f in files) Assert.Equal("{\"было\":1}", File.ReadAllText(f));
            Assert.False(Directory.Exists(Storage.PathOf(Path.Combine("backup", "before-update"))));
        }
        finally
        {
            for (int i = 0; i < files.Length; i++) { if (keep[i] == null) File.Delete(files[i]); else File.WriteAllBytes(files[i], keep[i]!); }
        }
    }

    [Fact]
    public async Task New_version_is_confirmed_only_after_quiet_watch()
    {
        // Аудит U-15: подтверждение только после проверки без ошибок и зависаний окна
        var (watch, every, answer) = (UpdateHealth.Watch, UpdateHealth.Every, UpdateHealth.Answer);
        UpdateHealth.Watch = TimeSpan.FromMilliseconds(120);
        UpdateHealth.Every = TimeSpan.FromMilliseconds(20);
        UpdateHealth.Answer = TimeSpan.FromMilliseconds(50);
        var log = new List<string>();
        try
        {
            PendingFor(Exe);
            UpdateHealth.Reset();
            Assert.True(Updater.AwaitingConfirmation);
            Assert.True(await UpdateHealth.WatchAsync(() => Task.FromResult(true), log.Add));
            Assert.False(Updater.AwaitingConfirmation);

            // Ошибка за время проверки: не подтверждается
            PendingFor(Exe);
            UpdateHealth.Reset();
            UpdateHealth.NoteError();
            Assert.False(await UpdateHealth.WatchAsync(() => Task.FromResult(true), log.Add));
            Assert.True(Updater.AwaitingConfirmation);

            // Окно не ответило: не подтверждается
            UpdateHealth.Reset();
            Assert.False(await UpdateHealth.WatchAsync(() => new TaskCompletionSource<bool>().Task, log.Add));
            Assert.True(Updater.AwaitingConfirmation);
            Assert.Contains(log, l => l.Contains("окно не отвечало"));
        }
        finally
        {
            (UpdateHealth.Watch, UpdateHealth.Every, UpdateHealth.Answer) = (watch, every, answer);
            UpdateHealth.Reset();
        }
    }

    [Fact]
    public void Quick_clean_exit_does_not_count_as_failed_start()
    {
        PendingFor(Exe);
        UpdateHealth.Reset();
        Assert.False(Updater.OnStartup()); // запуск засчитан: Starts = 1
        UpdateHealth.OnExit();             // вышли через минуту без ошибок: запуск не засчитывается
        var p = System.Text.Json.JsonSerializer.Deserialize<Updater.Pending>(File.ReadAllText(Storage.PathOf("update-pending.json")))!;
        Assert.Equal(0, p.Starts);

        Assert.False(Updater.OnStartup());
        UpdateHealth.NoteError();
        UpdateHealth.OnExit();             // с ошибкой засчитывается
        p = System.Text.Json.JsonSerializer.Deserialize<Updater.Pending>(File.ReadAllText(Storage.PathOf("update-pending.json")))!;
        Assert.Equal(1, p.Starts);
        UpdateHealth.Reset();
    }

    [Fact]
    public async Task Unsigned_github_tag_does_not_hide_a_signed_hotfix()
    {
        // Аудит U-13: тег 9.9.9 без подписи на GitHub; в быстром канале подписанное исправление новее программы
        var cur = UpdateChecker.CurrentVersion;
        var fake = new Version(9, 9, 9);
        var hot = new Version(cur.Major, cur.Minor, cur.Build + 1);
        var gh = new UpdateCheck(UpdateStatus.Available, new UpdateInfo(fake, "", ""), fake);
        var manifest = new HotfixChannel.Manifest { Version = hot.ToString(3), Zip = "x.zip", Sha256 = new string('A', 64) };
        var signed = UpdateChecker.ReleaseSigned;
        try
        {
            UpdateChecker.ReleaseSigned = (_, _) => Task.FromResult<bool?>(false);
            var r = UpdateChecker.Combine(await UpdateChecker.DemoteUnsignedAsync(gh, manifest, default), manifest, cur);
            Assert.Equal(hot, r.Info!.Version);
            Assert.NotNull(r.Info.Hotfix);

            // Связи нет — не прячем: как раньше
            UpdateChecker.ReleaseSigned = (_, _) => Task.FromResult<bool?>(null);
            Assert.Equal(fake, (await UpdateChecker.DemoteUnsignedAsync(gh, manifest, default)).Latest);

            // Установка уже отклонила подпись этой версии: без сети тоже не предлагается
            UpdateChecker.MarkUnverified(fake);
            Assert.Equal(cur, (await UpdateChecker.DemoteUnsignedAsync(gh, null, default)).Latest);
        }
        finally { UpdateChecker.ReleaseSigned = signed; UpdateChecker.ClearUnverified(); }
    }

    [Fact]
    public async Task Release_signature_presence_is_detected()
    {
        Publish();
        Assert.True(await Updater.ReleaseSignedAsync(V, default));
        _gh.Files.Remove(Updater.SigUrl(V));
        Assert.False(await Updater.ReleaseSignedAsync(V, default)); // ответили 404
        _gh.Offline = true;
        Assert.Null(await Updater.ReleaseSignedAsync(V, default));
    }

    [Fact]
    public void Three_failed_starts_roll_back_to_previous_version()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Backup)!);
        File.WriteAllBytes(Backup, "прежняя версия"u8.ToArray());
        PendingFor(Exe);

        // Первые три запуска новой версии упали до подтверждения: каждый раз только счетчик
        for (int i = 1; i <= 3; i++) Assert.False(Updater.OnStartup());
        Assert.Equal(OldExe, File.ReadAllBytes(Exe));
        Assert.Empty(_launched);

        // Четвертый: возвращается прежняя версия и запускается с пометкой, какая версия не запустилась
        Assert.True(Updater.OnStartup());
        Assert.Equal("прежняя версия"u8.ToArray(), File.ReadAllBytes(Exe));
        Assert.Equal(Updater.RolledBackArg + V.ToString(3), Assert.Single(_launched).Arguments);
        Assert.False(File.Exists(Storage.PathOf("update-pending.json")));

        // Неудачная версия отложена и убирается при следующем запуске
        Assert.True(File.Exists(Side(".bad.exe")));
        Assert.False(Updater.OnStartup());
        Assert.False(File.Exists(Side(".bad.exe")));
    }

    [Fact]
    public void Rollback_works_for_update_made_by_old_version()
    {
        // Обновление поставила 0.1.26: прежний файл лежит рядом как .old.exe, пути в отметке нет
        File.WriteAllBytes(Side(".old.exe"), "прежняя версия"u8.ToArray());
        PendingFor(null);
        for (int i = 1; i <= 3; i++) Assert.False(Updater.OnStartup());
        Assert.True(Updater.OnStartup());
        Assert.Equal("прежняя версия"u8.ToArray(), File.ReadAllBytes(Exe));
        Assert.False(File.Exists(Side(".old.exe")));
    }

    [Fact]
    public void Rollback_returns_old_DNEX_file_and_shortcut()
    {
        // Обновление переименовало DNEX.exe в CHIMERION.exe, новая версия не запускается: возвращается DNEX.exe
        var dnex = Path.Combine(_dir, "app", "DNEX.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(Backup)!);
        File.WriteAllBytes(Backup, "прежняя версия"u8.ToArray());
        PendingFor(dnex);
        for (int i = 1; i <= 3; i++) Assert.False(Updater.OnStartup());
        Assert.True(Updater.OnStartup());
        Assert.Equal("прежняя версия"u8.ToArray(), File.ReadAllBytes(dnex));
        Assert.False(File.Exists(Exe));
        Assert.Equal(dnex, Assert.Single(_launched).FileName);
        Assert.True(File.Exists(Path.Combine(_dir, "app", "DNEX.bad.exe"))); // его удалит сама прежняя версия при запуске
    }

    [Fact]
    public void Confirmed_start_moves_old_copies_out_of_program_folder()
    {
        File.WriteAllBytes(Side(".old.exe"), "прежняя версия"u8.ToArray());
        File.WriteAllBytes(Path.Combine(_dir, "app", "DNEX.prev.exe"), "совсем старая"u8.ToArray());
        PendingFor(null);
        Assert.False(Updater.OnStartup());
        Updater.ConfirmStarted();
        Assert.False(File.Exists(Storage.PathOf("update-pending.json")));
        Assert.Equal(new[] { Exe }, Directory.GetFiles(Path.Combine(_dir, "app")));
        Assert.Equal("прежняя версия"u8.ToArray(), File.ReadAllBytes(Backup)); // осталась самая новая из прежних
        Assert.Equal(new Version(0, 0), Updater.PreviousVersion() ?? new Version(0, 0)); // в тестовом файле номера нет
    }

    private static void MakeLink(string lnk, string target)
    {
        dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell")!)!;
        dynamic link = shell.CreateShortcut(lnk);
        link.TargetPath = target;
        link.Save();
    }

    private static string LinkTarget(string lnk)
    {
        dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell")!)!;
        return shell.CreateShortcut(lnk).TargetPath;
    }

    [Fact]
    public async Task Update_replaces_DNEX_on_desktop_with_CHIMERION()
    {
        // На рабочем столе DNEX.exe и ярлык на него. После обновления кнопкой там CHIMERION.exe, ярлык ведет на него
        File.Delete(Exe);
        UseExe("DNEX.exe");
        var dnex = Exe;
        var chimerion = Path.Combine(_dir, "app", "CHIMERION.exe");
        MakeLink(Path.Combine(_links, "DNEX.lnk"), dnex);
        MakeLink(Path.Combine(_links, "Other app.lnk"), Path.Combine(_dir, "other.exe"));
        Publish();
        await Install();
        Assert.Equal(NewExe, File.ReadAllBytes(chimerion));
        Assert.False(File.Exists(dnex));
        Assert.Equal(chimerion, LinkTarget(Path.Combine(_links, "CHIMERION.lnk")));
        Assert.False(File.Exists(Path.Combine(_links, "DNEX.lnk")));
        Assert.Equal(Path.Combine(_dir, "other.exe"), LinkTarget(Path.Combine(_links, "Other app.lnk")));
        Assert.Contains(Updater.ZipUrl(V), _gh.Requested);

        // Новая версия запустилась: отложенный DNEX.bad.exe убирается, в папке один файл
        Updater.ExePathOverride = chimerion;
        Assert.False(Updater.OnStartup());
        Assert.Equal(new[] { chimerion }, Directory.GetFiles(Path.Combine(_dir, "app")));
    }

    [Fact]
    public void DNEX_installed_by_old_updater_renames_itself_after_confirmed_start()
    {
        // 0.1.26 обновил DNEX.exe на месте. Новая версия после успешного запуска сама становится CHIMERION.exe
        File.Delete(Exe);
        UseExe("DNEX.exe");
        var dnex = Exe;
        MakeLink(Path.Combine(_links, "DNEX.lnk"), dnex);
        Updater.ConfirmStarted();
        var chimerion = Path.Combine(_dir, "app", "CHIMERION.exe");
        Assert.True(File.Exists(chimerion));
        Assert.False(File.Exists(dnex));
        Assert.Equal(chimerion, LinkTarget(Path.Combine(_links, "CHIMERION.lnk")));
    }

    [Fact]
    public void Manual_return_swaps_versions_through_backup()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Backup)!);
        File.WriteAllBytes(Backup, "прежняя версия"u8.ToArray());
        Updater.SwapWithPrevious();
        Assert.Equal("прежняя версия"u8.ToArray(), File.ReadAllBytes(Exe));
        Assert.Equal(OldExe, File.ReadAllBytes(Backup)); // вперед можно вернуться тем же способом
        Assert.True(File.Exists(Side(".bad.exe")));
    }

    [Fact]
    public async Task Release_before_rename_installs_from_DNEX_archive()
    {
        Publish(legacyOnly: true);
        await Install();
        Assert.Equal(NewExe, File.ReadAllBytes(Exe));
        Assert.Contains(Updater.ZipUrl(V, legacy: true), _gh.Requested);
        Assert.DoesNotContain(Updater.ZipUrl(V), _gh.Requested);
    }

    // ---------- Быстрые обновления через Cloudflare R2 ----------

    private const string R2 = "https://updates.example.r2.dev";

    /// <summary>Быстрое исправление в «бакете»: архив, его подпись, подписанный манифест.</summary>
    private HotfixChannel.Manifest PublishHotfix(Version hv, byte[]? zip = null, string notes = "Срочно поправлено отключение", ECDsa? signer = null, string at = R2)
    {
        zip ??= Zip("CHIMERION.exe", NewExe);
        var name = $"CHIMERION-{hv.ToString(3)}-win-x64.zip";
        string Sig(byte[] data) => Convert.ToBase64String((signer ?? _key).SignData(data, HashAlgorithmName.SHA256));
        _gh.Files[$"{at}/{name}"] = zip;
        _gh.Files[$"{at}/{name}.sig"] = System.Text.Encoding.ASCII.GetBytes(Sig(zip));
        var json = System.Text.Json.JsonSerializer.Serialize(new { version = hv.ToString(3), notes, zip = name, sha256 = Convert.ToHexString(SHA256.HashData(zip)), date = "2026-10-26" });
        var bytes = System.Text.Encoding.UTF8.GetBytes(json);
        _gh.Files[$"{at}/latest.json"] = bytes;
        _gh.Files[$"{at}/latest.json.sig"] = System.Text.Encoding.ASCII.GetBytes(Sig(bytes));
        return HotfixChannel.Parse(json, Sig(bytes), Updater.TrustedKey)!;
    }

    private void UseR2()
    {
        HotfixChannel.MirrorUrls = Array.Empty<string>();
        HotfixChannel.BaseUrl = R2;
        HotfixChannel.Http = new HttpClient(_gh);
    }

    [Fact]
    public async Task Hotfix_from_R2_installs_like_a_release()
    {
        UseR2();
        try
        {
            // Быстрое исправление собрано из этой же сборки: номер в архиве совпадает с V
            var m = PublishHotfix(V);
            var found = await HotfixChannel.CheckAsync(CancellationToken.None);
            Assert.Equal(V, found!.ParsedVersion);
            await Updater.InstallAsync(V, new Progress<(double?, string)>(), CancellationToken.None, m);
            Assert.Equal(NewExe, File.ReadAllBytes(Exe));
            Assert.DoesNotContain(_gh.Requested, u => u.Contains("github.com"));
        }
        finally { HotfixChannel.BaseUrl = RealHotfixBase; }
    }

    [Fact]
    public async Task Forged_hotfix_archive_in_bucket_is_not_installed()
    {
        UseR2();
        try
        {
            var m = PublishHotfix(V);
            // Кто-то получил доступ к бакету и подменил архив вместе с суммой в манифесте, но ключа автора у него нет
            using var stranger = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var forged = Zip("CHIMERION.exe", NewExe.Concat(new byte[] { 9 }).ToArray());
            _gh.Files[$"{R2}/{m.Zip}"] = forged;
            _gh.Files[$"{R2}/{m.Zip}.sig"] = System.Text.Encoding.ASCII.GetBytes(Convert.ToBase64String(stranger.SignData(forged, HashAlgorithmName.SHA256)));
            m.Sha256 = Convert.ToHexString(SHA256.HashData(forged));
            var e = await Assert.ThrowsAsync<UpdateException>(() => Updater.InstallAsync(V, new Progress<(double?, string)>(), CancellationToken.None, m));
            Assert.Contains("Подпись архива не прошла проверку", e.Message);
            AssertUntouched();
        }
        finally { HotfixChannel.BaseUrl = RealHotfixBase; }
    }

    [Fact]
    public async Task Hotfix_manifest_with_wrong_signature_is_ignored()
    {
        UseR2();
        try
        {
            using var stranger = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            PublishHotfix(new Version(V.Major, V.Minor, V.Build + 5), signer: stranger);
            Assert.Null(await HotfixChannel.CheckAsync(CancellationToken.None));
        }
        finally { HotfixChannel.BaseUrl = RealHotfixBase; }
    }

    // ---------- Свое зеркало в России ----------

    private const string Ru = "https://ru.example.test";

    private void UseMirror()
    {
        UseR2();
        HotfixChannel.MirrorUrls = new[] { Ru + "/" };
    }

    [Fact]
    public async Task Mirror_delivers_update_when_R2_and_GitHub_are_blocked()
    {
        UseMirror();
        try
        {
            PublishHotfix(V, at: Ru);
            _gh.Blocked = u => u.StartsWith(R2) || u.Contains("github");
            var (m, problem) = await HotfixChannel.CheckDetailedAsync(CancellationToken.None);
            Assert.Equal(UpdateFailure.None, problem);
            Assert.Equal(V, m!.ParsedVersion);
            Assert.Equal(new[] { Ru }, m.From);
            Assert.Equal($"{Ru}/{m.Zip}", HotfixChannel.ZipUrls(m)[0]);
            await Updater.InstallAsync(V, new Progress<(double?, string)>(), CancellationToken.None, m);
            Assert.Equal(NewExe, File.ReadAllBytes(Exe));
        }
        finally { HotfixChannel.BaseUrl = RealHotfixBase; }
    }

    [Fact]
    public async Task Forged_mirror_does_not_override_signed_R2()
    {
        UseMirror();
        try
        {
            PublishHotfix(V);
            using var stranger = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            PublishHotfix(new Version(V.Major, V.Minor, V.Build + 5), signer: stranger, at: Ru);
            var (m, problem) = await HotfixChannel.CheckDetailedAsync(CancellationToken.None);
            Assert.Equal(UpdateFailure.None, problem);
            Assert.Equal(V, m!.ParsedVersion);
            Assert.Equal(new[] { R2 }, m.From);
        }
        finally { HotfixChannel.BaseUrl = RealHotfixBase; }
    }

    [Fact]
    public async Task Release_files_come_from_mirror_before_proxies()
    {
        HotfixChannel.MirrorUrls = new[] { Ru };
        Publish();
        foreach (var url in new[] { Updater.ZipUrl(V), Updater.SigUrl(V), Updater.ShaUrl(V) })
            _gh.Files[$"{Ru}/{url[(url.LastIndexOf('/') + 1)..]}"] = _gh.Files[url];
        _gh.Blocked = u => u.StartsWith("https://github.com/");
        await Install();
        Assert.Equal(NewExe, File.ReadAllBytes(Exe));
        Assert.Contains($"{Ru}/{Updater.ZipName(V)}", _gh.Requested);
        Assert.DoesNotContain(_gh.Requested, u => GitHubMirrors.ReleaseProxies.Any(u.StartsWith));
    }

    [Fact]
    public void Release_urls_order_is_github_mirror_proxies()
    {
        HotfixChannel.MirrorUrls = new[] { Ru, "" };
        var urls = Updater.ReleaseFileUrls(Updater.ZipUrl(V)).ToList();
        Assert.Equal(Updater.ZipUrl(V), urls[0]);
        Assert.Equal($"{Ru}/{Updater.ZipName(V)}", urls[1]);
        Assert.Equal(2 + GitHubMirrors.ReleaseProxies.Length, urls.Count);
    }

    [Fact]
    public void Manifest_rejects_paths_and_bad_sums()
    {
        string Sig(string j) => Convert.ToBase64String(_key.SignData(System.Text.Encoding.UTF8.GetBytes(j), HashAlgorithmName.SHA256));
        var ok = "{\"version\":\"0.1.28\",\"zip\":\"CHIMERION-0.1.28-win-x64.zip\",\"sha256\":\"" + new string('a', 64) + "\"}";
        Assert.NotNull(HotfixChannel.Parse(ok, Sig(ok), Updater.TrustedKey));
        foreach (var bad in new[]
        {
            ok.Replace("CHIMERION-0.1.28-win-x64.zip", "../evil.zip"),
            ok.Replace("CHIMERION-0.1.28-win-x64.zip", "https://evil.example/CHIMERION-0.1.28-win-x64.zip"),
            ok.Replace(new string('a', 64), "123"),
            ok.Replace("0.1.28\",", "latest\","),
        })
            Assert.Null(HotfixChannel.Parse(bad, Sig(bad), Updater.TrustedKey));
    }

    [Fact]
    public void Newest_channel_wins()
    {
        var cur = new Version(0, 1, 27);
        HotfixChannel.Manifest Hot(string v) => new() { Version = v, Zip = $"CHIMERION-{v}-win-x64.zip", Sha256 = new string('A', 64), Notes = "срочно" };
        var ghSame = new UpdateCheck(UpdateStatus.UpToDate, null, cur);
        // Быстрое исправление новее программы и релиза GitHub: предлагается оно
        var r = UpdateChecker.Combine(ghSame, Hot("0.1.28"), cur);
        Assert.Equal(UpdateStatus.Available, r.Status);
        Assert.NotNull(r.Info!.Hotfix);
        // Вышел большой релиз новее исправления: предлагается релиз
        var ghBig = new UpdateCheck(UpdateStatus.Available, new UpdateInfo(new Version(0, 1, 30), "большой", "page"), new Version(0, 1, 30));
        Assert.Null(UpdateChecker.Combine(ghBig, Hot("0.1.28"), cur).Info!.Hotfix);
        // Исправление уже стоит
        Assert.Equal(UpdateStatus.UpToDate, UpdateChecker.Combine(ghSame, Hot("0.1.27"), cur).Status);
        // GitHub недоступен, R2 ответил: итог есть, а не «проверить не удалось»
        var ghFail = new UpdateCheck(UpdateStatus.Failed, null, null, "нет соединения");
        Assert.Equal(UpdateStatus.UpToDate, UpdateChecker.Combine(ghFail, Hot("0.1.27"), cur).Status);
        Assert.Equal(UpdateStatus.Available, UpdateChecker.Combine(ghFail, Hot("0.1.29"), cur).Status);
        // R2 выключен или не ответил: как раньше
        Assert.Same(ghFail, UpdateChecker.Combine(ghFail, null, cur));
    }
}
