using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using Dnex.Services;
using Xunit;

namespace Dnex.Tests;

/// <summary>
/// Аудит UI-12: в английском режиме наблюдение за текстом не держит элементы в памяти, а текст, который код
/// поменял позже, по-прежнему переводится.
/// </summary>
[Collection("scenarios")]
public class LocWatchTests
{
    private static Window Host(UIElement content)
    {
        var w = new Window { Content = content, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -3000, Width = 300, Height = 200 };
        w.Show();
        return w;
    }

    [Fact]
    public void Text_changed_by_code_later_is_still_translated()
    {
        Wpf.Run(() =>
        {
            var tb = new TextBlock { Text = "Главная" };
            var w = Host(new StackPanel { Children = { tb } });
            try
            {
                Loc.SetLanguage("en");
                Assert.Equal("Home", tb.Text);
                Assert.True(Loc.IsWatched(tb, TextBlock.TextProperty));
                tb.Text = "Настройки"; // код поставил новый русский текст после перевода
                Assert.Equal("Settings", tb.Text);
                Loc.SetLanguage("ru");
                Assert.Equal("Настройки", tb.Text);
            }
            finally { Loc.SetLanguage("ru"); w.Close(); }
        });
    }

    [Fact]
    public void Run_fragment_changed_by_code_is_translated()
    {
        Wpf.Run(() =>
        {
            var run = new Run("Главная");
            var tb = new TextBlock();
            tb.Inlines.Add(run);
            tb.Inlines.Add(new Run(" · 1"));
            var w = Host(new StackPanel { Children = { tb } });
            try
            {
                Loc.SetLanguage("en");
                Assert.Equal("Home", run.Text);
                run.Text = "Подключить";
                Assert.Equal("Connect", run.Text);
            }
            finally { Loc.SetLanguage("ru"); w.Close(); }
        });
    }

    private sealed class Row : System.ComponentModel.INotifyPropertyChanged
    {
        private string _status = "Проверка…";
        public string Status { get => _status; set { _status = value; PropertyChanged?.Invoke(this, new(nameof(Status))); } }
        public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
    }

    [Fact]
    public void Text_from_data_binding_is_translated_when_data_changes()
    {
        Wpf.Run(() =>
        {
            // Как ячейка таблицы серверов: текст приходит из привязки и меняется по ходу проверки
            var row = new Row();
            var tb = new TextBlock();
            tb.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding(nameof(Row.Status)) { Source = row });
            var w = Host(new StackPanel { Children = { tb } });
            try
            {
                Loc.SetLanguage("en");
                Assert.Equal("Checking…", tb.Text);
                row.Status = "Частично";
                Assert.Equal("Partial", tb.Text);
                Loc.SetLanguage("ru");
                Assert.Equal("Частично", tb.Text);
            }
            finally { Loc.SetLanguage("ru"); w.Close(); }
        });
    }

    [Fact]
    public void Watched_text_is_not_kept_in_memory()
    {
        Wpf.Run(() =>
        {
            try
            {
                Loc.SetLanguage("en");
                var gone = WatchAndDrop();
                for (int i = 0; i < 3; i++) { GC.Collect(); GC.WaitForPendingFinalizers(); }
                // Раньше подписка через DependencyPropertyDescriptor держала элемент, пока не придет Unloaded,
                // а у фрагмента Run и у не показанного элемента его не бывает: они оставались навсегда
                Assert.False(gone.Run.IsAlive, "фрагмент текста остался в памяти");
                Assert.False(gone.Block.IsAlive, "надпись осталась в памяти");
            }
            finally { Loc.SetLanguage("ru"); }
        });
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (WeakReference Run, WeakReference Block) WatchAndDrop()
    {
        var run = new Run("Главная");
        var tb = new TextBlock { Text = "Настройки" }; // элемент, который так и не показали
        Loc.Prop(run, Run.TextProperty);
        Loc.Prop(tb, TextBlock.TextProperty);
        Assert.True(Loc.IsWatched(run, Run.TextProperty) && Loc.IsWatched(tb, TextBlock.TextProperty));
        run.Text = "Подключить"; // наблюдатель работает
        Assert.Equal("Connect", run.Text);
        return (new WeakReference(run), new WeakReference(tb));
    }
}
