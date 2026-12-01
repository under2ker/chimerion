using System.Reflection;
using System.Windows;
using System.Windows.Threading;
using Dnex.Models;
using Dnex.Services;
using Xunit;

namespace Dnex.Tests;

/// <summary>Несохраненные настройки замечаются при уходе со страницы (аудит UI-09).</summary>
[Collection("scenarios")]
public class UnsavedSettingsTests
{
    static UnsavedSettingsTests() => XamlWindows.Prepare();

    private static void Click(SettingsWindow w, string handler) =>
        typeof(SettingsWindow).GetMethod(handler, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(w, new object[] { w, new RoutedEventArgs() });

    [Fact]
    public void Change_and_revert_are_noticed_precisely()
    {
        Wpf.Run(() =>
        {
            var live = new AppSettings { TimeoutSeconds = 5, CheckUpdates = true };
            Storage.Save("settings.json", live);
            var w = new SettingsWindow(() => live);
            w.Show(); // после показа окно само ничего не меняет: вопроса без правок не будет
            w.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            Assert.False(w.HasUnsavedChanges);
            w.CheckUpdatesBox.IsChecked = false;
            Assert.True(w.HasUnsavedChanges);
            w.CheckUpdatesBox.IsChecked = true; // вернули как было
            Assert.False(w.HasUnsavedChanges);
            w.TimeoutBox.Text = "25";
            Assert.True(w.HasUnsavedChanges);
            Click(w, "Cancel_Click");
            Assert.False(w.HasUnsavedChanges); // закрытое окно не спрашивает
        });
    }

    [Fact]
    public void Save_from_question_saves_and_clears()
    {
        Wpf.Run(() =>
        {
            var live = new AppSettings { TimeoutSeconds = 5 };
            Storage.Save("settings.json", live);
            var w = new SettingsWindow(() => live);
            w.TimeoutBox.Text = "25";
            w.RequestSave();
            Assert.True(w.Saved);
            Assert.False(w.HasUnsavedChanges);
            Assert.Equal(25, Storage.LoadOrCreate("settings.json", () => new AppSettings()).TimeoutSeconds);
        });
    }

    [Fact]
    public void Bad_value_keeps_window_and_changes()
    {
        Wpf.Run(() =>
        {
            var live = new AppSettings { TimeoutSeconds = 5 };
            Storage.Save("settings.json", live);
            var w = new SettingsWindow(() => live);
            w.TimeoutBox.Text = "999";
            w.RequestSave();
            Assert.False(w.Saved);
            Assert.True(w.HasUnsavedChanges);
            w.DiscardChanges();
            Assert.False(w.HasUnsavedChanges);
            Assert.Equal(5, Storage.LoadOrCreate("settings.json", () => new AppSettings()).TimeoutSeconds);
        });
    }
}

/// <summary>«Новое обращение» идет через проверку с отчетом (аудит UI-08).</summary>
[Collection("scenarios")]
public class NewTicketTests
{
    [Fact]
    public void New_ticket_runs_check_with_report()
    {
        var before = DiagnosticsWindow.ReportWithCheck;
        int calls = 0;
        DiagnosticsWindow.ReportWithCheck = () => calls++;
        try { DiagnosticsWindow.NewTicket(); }
        finally { DiagnosticsWindow.ReportWithCheck = before; }
        Assert.Equal(1, calls);
    }
}
