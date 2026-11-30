using System.Reflection;
using System.Windows;
using Dnex.Models;
using Dnex.Services;
using Xunit;

namespace Dnex.Tests;

/// <summary>Аудит P-10: окно настроек правит копию и при сохранении переносит только свои изменения.</summary>
public class SettingsMergeTests
{
    [Fact]
    public void Only_fields_changed_in_window_are_taken()
    {
        var opened = new AppSettings { TimeoutSeconds = 5, CheckUpdates = true, PingRefreshMinutes = 3 };
        var edited = SettingsMerge.Clone(opened);
        edited.TimeoutSeconds = 25; // поменяли в окне
        var current = SettingsMerge.Clone(opened);
        current.CheckUpdates = false; // а это за это время выключили из палитры

        var target = SettingsMerge.Apply(opened, edited, current);
        Assert.Equal(25, target.TimeoutSeconds);
        Assert.False(target.CheckUpdates);
        Assert.Equal(3, target.PingRefreshMinutes);
        Assert.Equal(new[] { nameof(AppSettings.TimeoutSeconds) }, SettingsMerge.Changed(opened, edited));
    }

    [Fact]
    public void Window_wins_when_both_changed_the_same_field()
    {
        var opened = new AppSettings { WatchdogSeconds = 60 };
        var edited = SettingsMerge.Clone(opened); edited.WatchdogSeconds = 120;
        var current = SettingsMerge.Clone(opened); current.WatchdogSeconds = 30;
        Assert.Equal(120, SettingsMerge.Apply(opened, edited, current).WatchdogSeconds);
    }

    [Fact]
    public void Language_and_split_dns_always_come_from_current()
    {
        var opened = new AppSettings { Language = "ru" };
        var edited = SettingsMerge.Clone(opened); edited.Language = "en"; edited.SplitDns.Enabled = true;
        var current = SettingsMerge.Clone(opened); current.Language = "ru"; current.SplitDns.Enabled = false;
        var target = SettingsMerge.Apply(opened, edited, current);
        Assert.Equal("ru", target.Language);
        Assert.False(target.SplitDns.Enabled);
    }

    [Fact]
    public void Colors_are_compared_by_content_and_not_shared_with_window()
    {
        var opened = new AppSettings();
        var edited = SettingsMerge.Clone(opened); edited.Colors["Accent"] = "#123456";
        var current = SettingsMerge.Clone(opened);
        var target = SettingsMerge.Apply(opened, edited, current);
        Assert.Equal("#123456", target.Colors["Accent"]);
        edited.Colors["Accent"] = "#000000"; // дальнейшие правки копии окна не текут в сохраненные настройки
        Assert.Equal("#123456", target.Colors["Accent"]);
        Assert.False(current.Colors.ContainsKey("Accent") && current.Colors["Accent"] == "#123456"); // current не тронут
    }

    [Fact]
    public void Nothing_changed_gives_current_values()
    {
        var opened = new AppSettings { TimeoutSeconds = 5 };
        var current = SettingsMerge.Clone(opened); current.TimeoutSeconds = 9; current.UsageSeconds = 1234;
        var target = SettingsMerge.Apply(opened, SettingsMerge.Clone(opened), current);
        Assert.Equal(9, target.TimeoutSeconds);
        Assert.Equal(1234, target.UsageSeconds); // счетчик, накопленный за время открытого окна, не теряется
        Assert.NotSame(current, target);
    }
}

/// <summary>То же на настоящем окне настроек: «Отмена», правка из палитры и замена объекта настроек при «Отменить».</summary>
[Collection("scenarios")]
public class SettingsWindowCopyTests
{
    private static void Click(SettingsWindow w, string handler) =>
        typeof(SettingsWindow).GetMethod(handler, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(w, new object[] { w, new RoutedEventArgs() });

    private static AppSettings OnDisk() => Storage.LoadOrCreate("settings.json", () => new AppSettings());

    static SettingsWindowCopyTests() => XamlWindows.Prepare();

    [Fact]
    public void Cancel_changes_nothing_in_memory_or_on_disk()
    {
        Wpf.Run(() =>
        {
            var live = new AppSettings { TimeoutSeconds = 5, CheckUpdates = true };
            Storage.Save("settings.json", live);
            var w = new SettingsWindow(() => live);
            w.TimeoutBox.Text = "25";
            w.CheckUpdatesBox.IsChecked = false;
            Click(w, "Cancel_Click");
            Assert.False(w.Saved);
            Assert.Equal(5, live.TimeoutSeconds);
            Assert.True(live.CheckUpdates);
            Assert.Equal(5, OnDisk().TimeoutSeconds);
        });
    }

    [Fact]
    public void Save_keeps_palette_change_made_while_window_was_open()
    {
        Wpf.Run(() =>
        {
            var live = new AppSettings { TimeoutSeconds = 5, CheckUpdates = true };
            Storage.Save("settings.json", live);
            var w = new SettingsWindow(() => live);
            w.TimeoutBox.Text = "25"; // правка в окне
            live.CheckUpdates = false; // палитра Ctrl+K, пока окно открыто
            Storage.Save("settings.json", live);
            Click(w, "Save_Click");
            Assert.True(w.Saved);
            var disk = OnDisk();
            Assert.Equal(25, disk.TimeoutSeconds);
            Assert.False(disk.CheckUpdates); // раньше «Сохранить» молча возвращало true
        });
    }

    [Fact]
    public void Save_uses_replaced_settings_object_after_undo()
    {
        Wpf.Run(() =>
        {
            var live = new AppSettings { PingRefreshMinutes = 3, WatchdogSeconds = 60 };
            Storage.Save("settings.json", live);
            var w = new SettingsWindow(() => live);
            w.WatchdogBox.Text = "120";
            live = new AppSettings { PingRefreshMinutes = 7, WatchdogSeconds = 60 }; // «Отменить» заменило объект
            Storage.Save("settings.json", live);
            Click(w, "Save_Click");
            var disk = OnDisk();
            Assert.Equal(120, disk.WatchdogSeconds);
            Assert.Equal(7, disk.PingRefreshMinutes);
        });
    }

    [Fact]
    public void Invalid_value_saves_nothing()
    {
        Wpf.Run(() =>
        {
            var live = new AppSettings { TimeoutSeconds = 5, CheckUpdates = true };
            Storage.Save("settings.json", live);
            var w = new SettingsWindow(() => live);
            w.CheckUpdatesBox.IsChecked = false;
            w.TimeoutBox.Text = "999"; // вне пределов: окно покажет ошибку
            Click(w, "Save_Click");
            Assert.False(w.Saved);
            Assert.True(live.CheckUpdates);
            Assert.True(OnDisk().CheckUpdates);
        });
    }
}

/// <summary>Окна из XAML в тестах: картинки (pack://application) ищутся в сборке программы, а не в сборке тестов.</summary>
internal static class XamlWindows
{
    private static bool _done;

    // Свойство меняется только один раз и запоминается в кэшах WPF, поэтому через поля
    public static void Prepare() => Wpf.Run(() =>
    {
        if (_done) return;
        _done = true;
        const BindingFlags S = BindingFlags.Static | BindingFlags.NonPublic;
        var asm = typeof(App).Assembly;
        typeof(Application).GetField("_resourceAssembly", S)?.SetValue(null, asm);
        typeof(System.Windows.Media.Visual).Assembly.GetType("System.Windows.Navigation.BaseUriHelper")?.GetField("_resourceAssembly", S)?.SetValue(null, asm);
        typeof(Application).Assembly.GetType("MS.Internal.AppModel.ResourceContainer")?.GetField("_applicationResourceManagerWrapper", S)?.SetValue(null, null);
    });
}
