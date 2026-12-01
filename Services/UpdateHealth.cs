namespace Dnex.Services;

/// <summary>
/// Проверка новой версии после обновления (аудит U-15, решение владельца 01.12.2026). Раньше обновление считалось
/// удачным, если процесс просто прожил 30 секунд, даже с зависшим окном. Теперь подтверждение — только после 5 минут
/// работы без явных проблем: ни одной необработанной ошибки и окно все время отвечает (проверка раз в 10 с, ответ за 5 с).
/// Проблемы есть — подтверждения нет, запуск засчитан как неудачный (после трех таких Updater.OnStartup вернет прежнюю
/// версию). Штатный выход раньше 5 минут без проблем запуск не засчитывает ни как удачный, ни как неудачный: иначе три
/// коротких запуска рабочей версии вернули бы старую.
/// </summary>
public static class UpdateHealth
{
    internal static TimeSpan Watch = TimeSpan.FromMinutes(5);
    internal static TimeSpan Every = TimeSpan.FromSeconds(10);
    internal static TimeSpan Answer = TimeSpan.FromSeconds(5);

    private static int _errors, _hangs, _state; // _state: 0 идет проверка, 1 подтверждено, 2 проблемы

    /// <summary>Необработанная ошибка в этой копии программы (окно ошибки, аварийное завершение).</summary>
    public static void NoteError() => Interlocked.Increment(ref _errors);

    public static bool Healthy => Volatile.Read(ref _errors) == 0 && Volatile.Read(ref _hangs) == 0;

    internal static void Reset() { _errors = 0; _hangs = 0; _state = 0; }

    /// <summary>
    /// Следить за новой версией Watch времени. ping — дошел ли пустой вызов до потока окна (false — окно не ответило
    /// за Answer). log — запись в журнал программы. Возвращает, подтверждено ли обновление.
    /// </summary>
    public static async Task<bool> WatchAsync(Func<Task<bool>> ping, Action<string> log, CancellationToken ct = default)
    {
        var end = DateTime.UtcNow + Watch;
        while (DateTime.UtcNow < end)
        {
            await Task.Delay(Every < end - DateTime.UtcNow ? Every : end - DateTime.UtcNow, ct);
            bool answered;
            try
            {
                var p = ping();
                answered = await Task.WhenAny(p, Task.Delay(Answer, ct)) == p && await p;
            }
            catch (Exception) when (!ct.IsCancellationRequested) { answered = false; }
            if (!answered) Interlocked.Increment(ref _hangs);
        }
        var to = UpdateChecker.CurrentVersion.ToString(3);
        if (Healthy)
        {
            if (Interlocked.CompareExchange(ref _state, 1, 0) != 0) return false;
            Updater.ConfirmStarted();
            log($"Обновление до {to} подтверждено: {Watch.TotalMinutes:0} минут без ошибок");
            return true;
        }
        Interlocked.Exchange(ref _state, 2);
        var why = new List<string>();
        if (_errors > 0) why.Add($"ошибок: {_errors}");
        if (_hangs > 0) why.Add($"окно не отвечало: {_hangs} раз");
        log($"Версия {to} работала с проблемами ({string.Join(", ", why)}), обновление не подтверждено. " +
            $"Если так будет {Updater.MaxUnconfirmedStarts} запуска подряд, программа вернет прежнюю версию");
        return false;
    }

    /// <summary>Штатный выход до конца проверки: без проблем запуск не засчитывается (см. описание класса).</summary>
    public static void OnExit()
    {
        if (Volatile.Read(ref _state) != 0) return;
        if (Healthy) Updater.ForgiveStart();
    }
}
