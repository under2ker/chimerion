using System.Windows;
using System.Windows.Threading;

namespace Dnex;

public partial class App : Application
{
    private static Mutex? _single;
    /// <summary>Сигнал от второй копии: «покажи окно». Вторая копия будит первую и закрывается.</summary>
    private static readonly string ShowSignal = @"Local\DNEX-show-window" + InstanceSuffix;

    /// <summary>
    /// Копия данных для тестов (DNEX_NO_AUTORESTORE=1 и свой DNEX_DATA_DIR): своя «единственная копия» на каждую папку
    /// данных. Такая копия DNS компьютера сама не меняет, поэтому может работать рядом с настоящей CHIMERION и с другими
    /// тестовыми копиями (tools/ui-shots.ps1 снимает темы параллельно). У обычного запуска суффикса нет.
    /// </summary>
    private static string InstanceSuffix =>
        Dnex.Services.Storage.TestCopy && Environment.GetEnvironmentVariable("DNEX_DATA_DIR") is { Length: > 0 } dir
            ? "-test-" + Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(System.Text.Encoding.UTF8.GetBytes(dir.ToLowerInvariant())))[..12]
            : "";
    private static EventWaitHandle? _show;

    /// <summary>Только один экземпляр: две копии CHIMERION, меняющие DNS одновременно, могли бы перепутать резервную копию.</summary>
    protected override void OnStartup(StartupEventArgs e)
    {
        int dohHelper = Array.IndexOf(e.Args, Dnex.Services.LegacyRelayCleanup.HelperArgument);
        if (dohHelper >= 0)
        {
            // Запуск заданием прежнего посредника DoH (0.1.120–0.1.125, запуск при входе в Windows). Посредник заменен
            // прокси внутри программы: убираем это задание и закрываемся, ничего не запуская
            string? channel = dohHelper + 1 < e.Args.Length ? e.Args[dohHelper + 1] : null;
            Shutdown(Dnex.Services.LegacyRelayCleanup.RunAsLegacyHelper(channel));
            return;
        }
        // Запуск заданием Планировщика: только включить или выключить обход zapret и закрыться (см. ZapretTask).
        // Без окна, трея и проверки второй копии: обычная CHIMERION в это время уже работает
        int helper = Array.IndexOf(e.Args, Dnex.Services.Tools.ZapretTask.HelperArg);
        if (helper >= 0)
        {
            Shutdown(Dnex.Services.Tools.ZapretTool.RunHelper(helper + 1 < e.Args.Length ? e.Args[helper + 1] : ""));
            return;
        }
        // Тестовый процесс создает App только ради ресурсов стилей: без запуска программы (окно, трей, проверка второй
        // копии, которая будила бы настоящую CHIMERION пользователя). Режимы помощников выше работают как обычно
        if (Environment.GetEnvironmentVariable("DNEX_TEST_HOST") == "1") { base.OnStartup(e); return; }
        bool first;
        try
        {
            _single = new Mutex(false, @"Local\DNEX-single-instance" + InstanceSuffix);
            // После обновления новая копия стартует, пока старая еще закрывается: ждем ее до 20 секунд
            try { first = _single.WaitOne(Dnex.Services.Updater.StartedByRestart ? TimeSpan.FromSeconds(20) : TimeSpan.Zero); }
            catch (AbandonedMutexException) { first = true; } // прежняя копия завершилась аварийно: мьютекс наш
        }
        // Мьютекс создала копия с правами администратора (автозапуск), а эта запущена без них: открыть его
        // не дают права. Это тоже значит «уже запущена», а не ошибка запуска
        catch (UnauthorizedAccessException) { first = false; }
        // Новая версия трижды не запустилась: OnStartup вернул прежнюю и запустил ее, эта копия закрывается
        if (first && Dnex.Services.Updater.OnStartup()) { Shutdown(); return; }
        if (!first)
        {
            // Повторный запуск ярлыком: просим работающую копию показать окно, как привыкли в других программах.
            // Если сигнал передать нельзя (копия с правами администратора или старая версия), подсказываем, где значок
            bool woke = false;
            try { using var ev = EventWaitHandle.OpenExisting(ShowSignal); woke = ev.Set(); }
            catch (Exception) { }
            if (!woke)
                DnexDialog.Show("CHIMERION уже запущена", "Значок программы в трее, рядом с часами. Если его не видно, раскройте скрытые значки стрелкой.", DialogKind.Info);
            Shutdown();
            return;
        }
        Dnex.Services.SupportTrace.Start();
        SupportTraceUi.Install();
        // Аварийный сброс DNS и в папке данных: переживет удаление папки программы (аудит DNS-14)
        Dnex.Services.ResetDnsCopy.Ensure(AppContext.BaseDirectory, Dnex.Services.Storage.Dir);
        Ui.ApplyMotionPreference(); // до первого окна: стили читают длительности при показе
        Ui.NameIconButtons();
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception error)
            {
                Dnex.Services.SupportTrace.Write("Аварийное завершение: " + Dnex.Services.SupportTrace.Error(error));
                // Падение вне окна раньше попадало только в подробный журнал, а в error.log и отчет — нет (аудит P-11)
                Dnex.Services.ErrorLog.Append($"{DateTime.Now:u} Аварийное завершение: {PrivacyGuard.Scrub(error.ToString())}\n");
                Dnex.Services.UpdateHealth.NoteError();
            }
            Dnex.Services.SupportTrace.Flush();
        };
        TaskScheduler.UnobservedTaskException += (_, args) =>
            Dnex.Services.SupportTrace.Write("Ошибка фоновой задачи: " + Dnex.Services.SupportTrace.Error(args.Exception));
        base.OnStartup(e);
        // Завершение только явное (App.ExitNow после закрытия главного окна), а не «закрылось последнее окно»:
        // забытое скрытое окно больше не держит процесс
        ShutdownMode = ShutdownMode.OnExplicitShutdown;

        MainWindow win;
        try { win = new MainWindow(); }
        catch (Exception ex)
        {
            // Окно не создалось: без этого процесс оставался висеть без окна и без значка (аудит P-03)
            Dnex.Services.SupportTrace.Write("Окно не создалось при запуске: " + Dnex.Services.SupportTrace.Error(ex));
            Dnex.Services.SupportTrace.Flush();
            Dnex.Services.ErrorLog.Append($"{DateTime.Now:u} Запуск: {PrivacyGuard.Scrub(ex.ToString())}\n");
            System.Windows.MessageBox.Show("CHIMERION не смог запуститься: " + ex.Message + "\n\nПодробности записаны в error.log в папке "
                + Dnex.Services.Storage.Dir + ". Если вы меняли settings.json вручную, переименуйте его: программа создаст новый.",
                "CHIMERION", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
            return;
        }
        MainWindow = win;
        try
        {
            _show = new EventWaitHandle(false, EventResetMode.AutoReset, ShowSignal);
            new Thread(() =>
            {
                while (_show.WaitOne()) Dispatcher.BeginInvoke(new Action(win.ShowFromTray));
            }) { IsBackground = true, Name = "CHIMERION show signal" }.Start();
        }
        catch (Exception) { /* без сигнала вторая копия просто подскажет, где значок */ }
        // Запуск вместе с Windows: окно не создается вовсе, работает трей. Окно, показанное в первые секунды
        // после входа в систему (пока не готовы видеодрайвер и DWM), оставалось черным до закрытия.
        // Теперь оно создается при первом открытии из трея, когда система уже загружена.
        if (Dnex.Services.AutoStart.StartedHidden) _ = win.StartHiddenAsync();
        else win.Show();
    }

    /// <summary>
    /// Завершить программу. Страховка: если процесс не завершился за 8 секунд (зависшая операция в другом потоке),
    /// он закрывается принудительно, а в error.log остается запись для разбора.
    /// </summary>
    /// <summary>Программа закрывается: окна не задают вопросов при закрытии.</summary>
    internal static bool Exiting;

    public static void ExitNow()
    {
        Exiting = true;
        // Запись, отложенная из-за занятого файла (настройки, серверы), иначе пропадала при выходе (аудит P-17)
        if (Dnex.Services.Storage.HasPending && !Dnex.Services.Storage.FlushPending(TimeSpan.FromSeconds(3)))
            Dnex.Services.ErrorLog.Append($"{DateTime.Now:u} При выходе не удалось сохранить изменения: файл в папке данных занят другой программой\n");
        Dnex.Services.SupportTrace.Write("Запрошено завершение программы");
        Dnex.Services.SupportTrace.Flush();
        var guard = new Thread(() =>
        {
            Thread.Sleep(TimeSpan.FromSeconds(8));
            Dnex.Services.ErrorLog.Append($"{DateTime.Now:u} Выход не завершился за 8 секунд, процесс закрыт принудительно\n");
            Environment.Exit(0);
        }) { IsBackground = true, Name = "CHIMERION exit guard" };
        guard.Start();
        Current?.Dispatcher.BeginInvoke(new Action(() => Current?.Shutdown()));
    }

    private void OnUnhandled(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Dnex.Services.SupportTrace.Write("Ошибка интерфейса: " + Dnex.Services.SupportTrace.Error(e.Exception));
        Dnex.Services.SupportTrace.Flush();
        Dnex.Services.ErrorLog.Append($"{DateTime.Now:u} {PrivacyGuard.Scrub(e.Exception.ToString())}\n");
        Dnex.Services.UpdateHealth.NoteError(); // новая версия с ошибкой не подтверждается (аудит U-15)
        e.Handled = true;
        // Ошибка из таймера повторялась бы каждые несколько секунд и открывала пачку окон (аудит UI-13): пока окно
        // об ошибке открыто, следующие только пишутся в error.log
        if (_errorDialogOpen) return;
        _errorDialogOpen = true;
        try
        {
            DnexDialog.Show("Что-то пошло не так", e.Exception.Message + "\n\nПодробности записаны в error.log. Если ошибка повторяется, перезапустите программу.",
                DialogKind.Error, "Ошибка");
        }
        finally { _errorDialogOpen = false; }
    }

    private static bool _errorDialogOpen;

    protected override void OnExit(ExitEventArgs e)
    {
        Dnex.Services.SupportTrace.Write($"Конец сеанса; код выхода={e.ApplicationExitCode}");
        Dnex.Services.SupportTrace.Flush();
        base.OnExit(e);
    }
}
