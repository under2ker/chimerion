using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Dnex.Controls;
using Dnex.Models;
using Dnex.Services;
using Xunit;

namespace Dnex.Tests;

/// <summary>Облачко загрузки: содержимое вариантов, задержка 200 мс, одна плашка на окно, итог.</summary>
[Collection("scenarios")]
public class LoadingCloudTests
{
    [Fact]
    public void Counter_only_when_progress_is_measurable()
    {
        Assert.Null(new CloudContent("Проверяю серверы…").Counter);
        Assert.Equal("8 из 24", new CloudContent("Проверяю серверы…", Done: 8, Total: 24).Counter);
        Assert.Equal("42%", new CloudContent("Скачиваю обновление…", Fraction: .42).Counter);
        Assert.Equal("24 из 24", new CloudContent("x", Done: 30, Total: 24).Counter);
        Assert.Equal(1.0, new CloudContent("x", Fraction: 3).Share);
    }

    [Fact]
    public void Settings_choose_look_motion_and_results()
    {
        Loading.Apply(new AppSettings { LoadingStyle = "progress", LoadingMotion = "shine", LoadingResults = false });
        Assert.Equal("progress", Loading.Look);
        Assert.Equal("shine", Loading.Motion);
        Assert.False(Loading.Results);
        Loading.Apply(new AppSettings { LoadingStyle = "чужое", LoadingMotion = "" }); // испорченный файл: варианты по умолчанию
        Assert.Equal("main", Loading.Look);
        Assert.Equal("wave", Loading.Motion);
        Loading.Apply(new AppSettings());
        Assert.True(Loading.Results);
    }

    [Fact]
    public void Without_window_operation_is_harmless()
    {
        using var op = Loading.Begin(null, "Проверяю…");
        op.Progress(1, 2);
        op.Percent(.5);
        op.Stage("Дальше…");
        op.Done("Готово");
        op.Done("Второй раз ничего не делает");
    }

    private static void Pump()
    {
        var f = new System.Windows.Threading.DispatcherFrame();
        System.Windows.Threading.Dispatcher.CurrentDispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, () => f.Continue = false);
        System.Windows.Threading.Dispatcher.PushFrame(f);
    }

    private static Window NewWindow()
    {
        var w = new Window { Width = 520, Height = 320, Content = new Grid(), ShowInTaskbar = false, WindowStyle = WindowStyle.None, Left = -3000, Top = -3000, ShowActivated = false };
        w.Show();
        return w;
    }

    private static CloudHost Host(Window w) =>
        (CloudHost)typeof(Loading).GetMethod("HostFor", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, new object?[] { w })!;

    [Fact]
    public void Short_action_never_shows_cloud_and_long_one_does()
    {
        Wpf.Run(() =>
        {
            Loading.Apply(new AppSettings());
            var w = NewWindow();
            try
            {
                var quick = Loading.Begin(w, "Сохраняю настройки…");
                quick.Done("Настройки сохранены"); // закончилось до 200 мс
                Pump();
                Assert.False(Loading.IsShown(w));

                var slow = Loading.Begin(w, "Проверяю серверы…", "Проверяю…");
                Pump();
                Assert.False(Loading.IsShown(w)); // 200 мс еще не прошли
                Host(w).Reveal(slow);
                Assert.True(Loading.IsShown(w));
                slow.Progress(8, 24);
                Assert.Equal("8 из 24", Loading.CloudOf(w)!.Content!.Counter);
                slow.Done("Работают 5 из 24");
                var c = Loading.CloudOf(w)!.Content!;
                Assert.Equal(LoadResult.Ok, c.Result);
                Assert.Equal("Работают 5 из 24", c.Title);
            }
            finally { w.Close(); }
        });
    }

    [Fact]
    public void One_cloud_for_parallel_actions_and_no_result_over_running_one()
    {
        Wpf.Run(() =>
        {
            Loading.Apply(new AppSettings());
            var w = NewWindow();
            try
            {
                var a = Loading.Begin(w, "Проверяю серверы…");
                var b = Loading.Begin(w, "Подключаю…");
                Host(w).Reveal(a); Host(w).Reveal(b);
                Assert.Equal("Подключаю…", Loading.CloudOf(w)!.Content!.Title); // видно последнее начатое
                b.Done("Подключено");
                // Проверка еще идет: итог подключения не закрывает ее ход, плашка возвращается к проверке
                Assert.Equal("Проверяю серверы…", Loading.CloudOf(w)!.Content!.Title);
                Assert.Null(Loading.CloudOf(w)!.Content!.Result);
                a.Done("Проверка закончена", LoadResult.Warn);
                Assert.Equal(LoadResult.Warn, Loading.CloudOf(w)!.Content!.Result);
            }
            finally { w.Close(); }
        });
    }

    [Fact]
    public void Results_off_hides_cloud_right_after_action()
    {
        Wpf.Run(() =>
        {
            Loading.Apply(new AppSettings { LoadingResults = false });
            Pump();
            var w = NewWindow();
            try
            {
                var a = Loading.Begin(w, "Готовлю отчет…");
                Host(w).Reveal(a);
                Assert.True(Loading.IsShown(w));
                a.Done("Отчет готов");
                Assert.False(Loading.IsShown(w));
            }
            finally { w.Close(); Loading.Apply(new AppSettings()); }
        });
    }

    /// <summary>Все варианты в одну картинку (смотреть глазами: tests\...\bin\loading-cloud-*.png).</summary>
    [Fact]
    public void Renders_every_look_in_both_themes()
    {
        Wpf.Run(() =>
        {
            foreach (var dark in new[] { true, false })
            {
                ThemeColors.Apply(new Dictionary<string, string>(), dark ? "dark" : "light");
                var panel = new StackPanel { Margin = new Thickness(16) };
                panel.SetResourceReference(Panel.BackgroundProperty, "Bg");
                var samples = new (string Look, CloudContent C)[]
                {
                    ("main", new("Проверяю серверы…")),
                    ("main", new("Проверяю серверы…", Done: 8, Total: 24)),
                    ("compact", new("Проверяю серверы…", "Проверяю…")),
                    ("detailed", new("Включаю защиту…", Detail: "Подбираю рабочий сервер")),
                    ("progress", new("Скачиваю обновление…", Fraction: .42)),
                    ("progress", new("Проверяю серверы…", Done: 8, Total: 24)),
                    ("main", new("Настройки сохранены", Result: LoadResult.Ok)),
                    ("main", new("Сервер не ответил", Result: LoadResult.Bad)),
                    ("compact", new("Проверка отменена", Result: LoadResult.Cancel)),
                };
                foreach (var (look, c) in samples)
                {
                    var cloud = new StatusCloud { Margin = new Thickness(0, 0, 0, 14), HorizontalAlignment = HorizontalAlignment.Left };
                    cloud.Configure(look, "wave");
                    cloud.Render(c);
                    panel.Children.Add(cloud);
                    cloud.Measure(new Size(400, double.PositiveInfinity));
                    Assert.True(cloud.DesiredSize.Height >= (look == "compact" ? 35 : 46) - 0.5, $"{look}: {cloud.DesiredSize}");
                    if (look is "detailed" or "progress") Assert.Equal(280, cloud.DesiredSize.Width + 0, 0);
                    Assert.False(cloud.IsHitTestVisible);
                }
                panel.Measure(new Size(420, double.PositiveInfinity));
                panel.Arrange(new Rect(panel.DesiredSize));
                panel.UpdateLayout();
                var bmp = new RenderTargetBitmap((int)Math.Ceiling(panel.ActualWidth + 32), (int)Math.Ceiling(panel.ActualHeight + 32), 96, 96, PixelFormats.Pbgra32);
                bmp.Render(panel);
                var enc = new PngBitmapEncoder();
                enc.Frames.Add(BitmapFrame.Create(bmp));
                using var f = File.Create(Path.Combine(AppContext.BaseDirectory, $"loading-cloud-{(dark ? "dark" : "light")}.png"));
                enc.Save(f);
            }
            ThemeColors.Apply(new Dictionary<string, string>(), "dark");
        });
    }

    /// <summary>Вкладка «Загрузка» в настоящем окне настроек: выбор пишется в копию, «Сохранить» его сохраняет.</summary>
    [Fact]
    public void Settings_tab_picks_look_and_saves_on_save()
    {
        XamlWindows.Prepare();
        Wpf.Run(() =>
        {
            var live = new AppSettings();
            Storage.Save("settings.json", live);
            var w = new SettingsWindow(() => live) { Left = -4000, Top = -4000, ShowActivated = false, ShowInTaskbar = false, Width = 1180, Height = 900 };
            w.Show();
            try
            {
                typeof(SettingsWindow).GetMethod("ShowPage", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(w, new object[] { "Loading" });
                w.UpdateLayout();
                Assert.Equal(Visibility.Visible, w.PageLoading.Visibility);
                var tiles = Find<ClickTile>(w.PageLoading).ToList();
                Assert.Equal(4 + 3, tiles.Count); // четыре вида и три движения
                tiles[3].Raise(); // «С прогрессом»
                Find<ClickTile>(w.PageLoading).ToList()[6].Raise(); // «Блик»
                Assert.Equal("main", live.LoadingStyle); // до «Сохранить» настоящие настройки не меняются
                w.UpdateLayout();
                Snap(w.PageLoading, "loading-settings-tab.png");
                w.PlayLoadingDemo();
                typeof(SettingsWindow).GetMethod("Save_Click", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(w, new object[] { w, new RoutedEventArgs() });
                var disk = Storage.LoadOrCreate("settings.json", () => new AppSettings());
                Assert.Equal("progress", disk.LoadingStyle);
                Assert.Equal("shine", disk.LoadingMotion);
            }
            finally { w.Close(); }
        });
    }

    private static IEnumerable<T> Find<T>(DependencyObject root) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var c = VisualTreeHelper.GetChild(root, i);
            if (c is T t) yield return t;
            foreach (var x in Find<T>(c)) yield return x;
        }
    }

    private static void Snap(FrameworkElement e, string name)
    {
        var bmp = new RenderTargetBitmap((int)e.ActualWidth, (int)e.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        bmp.Render(e);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(bmp));
        using var f = File.Create(Path.Combine(AppContext.BaseDirectory, name));
        enc.Save(f);
    }
}
