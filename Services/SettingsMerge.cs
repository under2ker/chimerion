using System.Reflection;
using System.Text.Json;
using Dnex.Models;

namespace Dnex.Services;

/// <summary>
/// Окно настроек работает с копией (аудит P-10): «Отмена» ничего не меняет, а «Сохранить» переносит в самые свежие
/// настройки только поля, которые человек поменял в окне. Изменения, сделанные за это время в другом месте (палитра Ctrl+K,
/// «Отменить», счетчик использования), не затираются значениями, которые окно держало с момента открытия.
/// </summary>
public static class SettingsMerge
{
    /// <summary>
    /// Поля, которые окно настроек сохраняет сразу, мимо «Сохранить»: язык и «Два DNS». Они всегда берутся из текущих
    /// настроек, как и раньше.
    /// </summary>
    public static readonly IReadOnlySet<string> SavedImmediately = new HashSet<string> { nameof(AppSettings.Language), nameof(AppSettings.SplitDns) };

    private static readonly PropertyInfo[] Props = typeof(AppSettings).GetProperties(BindingFlags.Public | BindingFlags.Instance)
        .Where(p => p.CanRead && p.CanWrite && p.GetIndexParameters().Length == 0).ToArray();

    /// <summary>Глубокая копия через тот же JSON, которым настройки пишутся на диск.</summary>
    public static AppSettings Clone(AppSettings s) =>
        JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(s, Storage.Options), Storage.Options) ?? new AppSettings();

    /// <summary>
    /// Новая копия current, в которую перенесены поля, различающиеся у opened (снимок при открытии окна) и edited
    /// (копия после правок в окне). current не меняется.
    /// </summary>
    public static AppSettings Apply(AppSettings opened, AppSettings edited, AppSettings current)
    {
        var target = Clone(current);
        foreach (var p in Props)
        {
            if (SavedImmediately.Contains(p.Name)) continue;
            var was = JsonSerializer.Serialize(p.GetValue(opened), p.PropertyType, Storage.Options);
            var now = JsonSerializer.Serialize(p.GetValue(edited), p.PropertyType, Storage.Options);
            if (was == now) continue;
            // Значение берется из копии через JSON: ссылки на списки и словари окна в настройки не попадают
            p.SetValue(target, JsonSerializer.Deserialize(now, p.PropertyType, Storage.Options));
        }
        return target;
    }

    /// <summary>Имена полей, которые человек поменял в окне (для журнала и тестов).</summary>
    public static List<string> Changed(AppSettings opened, AppSettings edited) =>
        Props.Where(p => !SavedImmediately.Contains(p.Name) &&
                         JsonSerializer.Serialize(p.GetValue(opened), p.PropertyType, Storage.Options) !=
                         JsonSerializer.Serialize(p.GetValue(edited), p.PropertyType, Storage.Options))
             .Select(p => p.Name).ToList();
}
