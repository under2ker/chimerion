using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Dnex.Models;
using Dnex.Services;
using Dnex.Services.Tools;

namespace Dnex;

/// <summary>Значок в трее и его меню</summary>
public partial class MainWindow
{
    private System.Windows.Forms.ToolStripMenuItem? _trayTg, _trayZapret;


    private System.Windows.Forms.NotifyIcon? _tray;
    private System.Windows.Forms.ToolStripLabel? _trayStatus;
    private bool _exitRequested;
    private bool _sessionEnding;
    private TrayPingStrip? _trayPing;
    private System.Windows.Forms.ToolStripLabel? _trayStab;
    private TrayServiceStrip? _traySvc;
    private NetSnapshot? _traySnap;
    private bool _trayBusy;

    /// <summary>Фоновая проверка сервисов для трея: раз в 5 минут. Таймер перезапускается после каждой проверки.</summary>
    private readonly DispatcherTimer _trayTimer = new() { Interval = TimeSpan.FromMinutes(5) };

    private void SetTraySnapshot(NetSnapshot? snap)
    {
        if (snap != null)
        {
            _traySnap = snap;
            SyncActiveSummary(snap);
            CheckEgressChange(snap);
            TrackEgress(snap);
            _ = CheckServiceHealthAsync(snap);
        }
        UpdateTrayServices();
        UpdateHeaderStats();
        if (snap != null)
        {
            bool connected = !_dnsUnconfirmed && DnsSwitcher.GetActive() != null;
            // Пока подключено, проверка каждые 5 минут обновляет и блок «Проверка подключения» в полном виде
            if (connected && !_compact && !_busyConn) _after = snap;
            if (_compact || connected) ShowCompare();
        }
        _trayTimer.Stop();
        _trayTimer.Start();
    }

    /// <summary>
    /// Результат проверки подключения пишем в строку активного сервера: таблица показывает то, что видит пользователь
    /// при подключении, а не старую проверку сервера. Остальные серверы не меняются.
    /// </summary>
    private void SyncActiveSummary(NetSnapshot snap)
    {
        if (_dnsUnconfirmed || snap.Services.Count == 0) return;
        var active = DnsSwitcher.GetActive();
        var srv = active == null ? null : _servers.FirstOrDefault(x => x.Id == active.ServerId);
        if (srv == null) return;
        string Mark(ServiceState x) => x.Unconfirmed ? "не подтвержден" : x.Access.StartsWith("✓") ? "✓" : x.Access.Contains("закрыт") ? "✗ регион" : "✗";
        srv.Summary = string.Join(" · ", snap.Services.Select(x => $"{x.Name} {Mark(x)}"));
        // Выход активного сервера, измеренный этой проверкой, идет в историю постоянства выхода
        if (snap.Services.FirstOrDefault(x => x.Name == "Claude" && x.Proxied && snap.Measured(x))?.Egress is { } exit) srv.NoteExit(exit);
        srv.Status = snap.Services.All(x => x.Access.StartsWith("✓")) ? ServerStatus.Ok
                   : snap.Services.Any(x => x.Access.StartsWith("✓")) ? ServerStatus.Partial
                   : snap.Services.Any(x => x.Unconfirmed) ? ServerStatus.Unknown : ServerStatus.Fail;
    }

    private DateTime _trayFullAt = DateTime.MinValue;
    private NetSnapshot? _trayFull;

    /// <summary>
    /// Облегченная проверка страну не узнает: для показа подставляем ту, что узнала последняя полная, чтобы колонка
    /// «Где» не мигала. Только если та проверка была при этом же подключении и в этой же сети. Перенесенная страна
    /// сохраняет время своего измерения (NetSnapshot.Measured), поэтому защита аккаунтов ее второй раз не засчитывает.
    /// </summary>
    private void KeepEgress(NetSnapshot snap)
    {
        var last = new[] { _trayFull, _after }.Where(x => x != null && x.Taken > _connChangedAt && x.Taken > _netChangedAt)
                                             .OrderByDescending(x => x!.Taken).FirstOrDefault();
        if (last == null) return;
        snap.Egress ??= last.Egress;
        snap.EgressCity ??= last.EgressCity;
        snap.EgressOrg ??= last.EgressOrg;
        for (int i = 0; i < snap.Services.Count; i++)
        {
            var service = snap.Services[i];
            var previous = last.Services.FirstOrDefault(x => x.Name == service.Name);
            snap.Services[i] = service.WithLastSite(previous) with { Egress = service.Egress ?? previous?.Egress };
        }
    }

    /// <summary>Проверяет сервисы в фоне для трея. Повторный вызов во время проверки пропускается.</summary>
    private async Task RefreshTrayServicesAsync()
    {
        if (_trayBusy) return;
        _trayBusy = true;
        try
        {
            // Полная проверка (сайты сервисов и страна выхода) раз в час, в остальное время облегченная: по запросу к API
            bool full = DateTime.Now - _trayFullAt >= TimeSpan.FromHours(1);
            var snap = await ConnectionProbe.TakeAsync(_settings, light: !full);
            if (full) { _trayFullAt = DateTime.Now; _trayFull = snap; }
            else KeepEgress(snap);
            SetTraySnapshot(snap);
        }
        catch (Exception ex)
        {
            Log("Трей: проверка сервисов не удалась: " + ex.Message);
        }
        finally
        {
            _trayBusy = false;
            if (!_trayTimer.IsEnabled) _trayTimer.Start(); // после ошибки отсчет все равно идет
        }
    }

    private void SetupTray()
    {
        // Меню узкое и высокое: ИИ-сервисы — ряд значков в одну строку, пинг и стабильность — отдельными строками.
        var menu = new System.Windows.Forms.ContextMenuStrip
        {
            Renderer = new TrayRenderer(),
            Font = new System.Drawing.Font("Segoe UI", 9.5f),
            BackColor = Palette.Get("MenuBg"),
            ForeColor = Palette.Get("Text"),
            ShowImageMargin = false,
            ShowCheckMargin = false,
            // Без боковых отступов: пункты меню WinForms ставит от левого края, надписи — с отступом меню.
            // Одинаковая ширина и ноль по бокам выравнивают все строки по одной линии
            Padding = new System.Windows.Forms.Padding(0, TrayScale.Px(4), 0, TrayScale.Px(4)),
        };
        menu.Opened += (_, _) => TrayMenu.Round(menu);
        var pad = new System.Windows.Forms.Padding(TrayScale.Px(12), TrayScale.Px(8), TrayScale.Px(12), TrayScale.Px(8));
        // Строки статуса не выделяются при наведении: это надписи, а не пункты.
        _trayStatus = new System.Windows.Forms.ToolStripLabel("Не подключено") { Padding = pad, Tag = "dot-off" };
        menu.Items.Add(_trayStatus);
        _trayPing = new TrayPingStrip();
        menu.Items.Add(new System.Windows.Forms.ToolStripControlHost(_trayPing)
        {
            AutoSize = false,
            Size = _trayPing.Size,
            Margin = System.Windows.Forms.Padding.Empty,
            Padding = System.Windows.Forms.Padding.Empty,
            BackColor = Palette.Get("MenuBg"),
        });
        _trayStab = new System.Windows.Forms.ToolStripLabel("Стабильность: —") { Padding = pad, Tag = "activity" };
        menu.Items.Add(_trayStab);
        menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
        _traySvc = new TrayServiceStrip(_settings.Targets.Where(x => x.Enabled).Select(x => x.Name));
        menu.Items.Add(new System.Windows.Forms.ToolStripControlHost(_traySvc)
        {
            AutoSize = false,
            Size = _traySvc.Size,
            Margin = System.Windows.Forms.Padding.Empty,
            Padding = System.Windows.Forms.Padding.Empty,
            BackColor = Palette.Get("MenuBg"),
        });
        menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
        menu.Items.Add(TrayItem("Открыть", () => ShowFromTray(), "layout-dashboard"));
        menu.Items.Add(TrayItem("Поиск и команды", OpenPalette, "search"));
        menu.Items.Add(TrayItem("Переключить на лучший", () => _ = SwitchToBestAsync(), "arrow-left-right"));
        menu.Items.Add(TrayItem("Не открывается…", () => { ShowFromTray(); OpenHelpWizard(); }, "circle-help"));
        menu.Items.Add(TrayItem("Сайты", () => { ShowFromTray(); OpenSites(); }, "globe"));
        _traySession = TrayItem("Защищенный сеанс: включить", () => SetSession(!SessionOn), "lock");
        menu.Items.Add(_traySession);
        menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
        _trayTg = TrayItem("Telegram: включить", () => _ = ToggleToolFromTrayAsync(_tools[0]), "send");
        _trayZapret = TrayItem("YouTube и Discord: включить", () => _ = ToggleToolFromTrayAsync(_tools[1]), "zap");
        menu.Items.Add(_trayTg);
        menu.Items.Add(_trayZapret);
        // Режимы в один клик: подменю «Режим»
        var modes = new System.Windows.Forms.ToolStripMenuItem("Режим") { Padding = new System.Windows.Forms.Padding(TrayScale.Px(12), TrayScale.Px(8), TrayScale.Px(12), TrayScale.Px(8)), Tag = "sliders-horizontal" };
        modes.DropDown.BackColor = menu.BackColor;
        modes.DropDown.ForeColor = menu.ForeColor;
        modes.DropDown.Renderer = menu.Renderer;
        modes.DropDown.Padding = new System.Windows.Forms.Padding(0, TrayScale.Px(4), 0, TrayScale.Px(4));
        // Подменю без пустого поля под картинки (из-за него текст стоял далеко от края) и в том же виде, что меню
        if (modes.DropDown is System.Windows.Forms.ToolStripDropDownMenu ddm) { ddm.ShowImageMargin = false; ddm.ShowCheckMargin = false; }
        modes.DropDown.Opened += (_, _) => TrayMenu.Round(modes.DropDown);
        foreach (var (mode, title, hint, icon, _, _, _) in Modes)
        {
            var mi = TrayItem(title, () => _ = ApplyModeAsync(mode), icon);
            mi.ToolTipText = hint;
            modes.DropDownItems.Add(mi);
        }
        menu.Items.Add(modes);
        menu.Opening += (_, _) => { UpdateToolsTray(); UpdateSessionTray(); TranslateTray(); }; // состояние могло поменяться само (программу закрыли вручную)
        menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
        menu.Items.Add(TrayItem("Выход", ExitFromTray, "log-out"));
        // Ширина пунктов задана явно: раньше пункты выходили шире меню (291 против 264) и стрелка подменю обрезалась
        FixWidths(menu.Items, TrayWidth.Menu);
        FixWidths(modes.DropDownItems, TrayScale.Px(190));
        menu.Opening += (_, _) => FitMenu(menu, TrayWidth.Menu);
        modes.DropDown.Opening += (_, _) => FitMenu(modes.DropDown, TrayScale.Px(190));
        // Режим скрытия данных: меню трея тоже не попадает в захват экрана
        menu.Opened += (_, _) => PrivacyGuard.MarkHandle(menu.Handle);
        modes.DropDown.Opened += (_, _) => PrivacyGuard.MarkHandle(modes.DropDown.Handle);

        _tray = new System.Windows.Forms.NotifyIcon
        {
            Icon = Controls.Brand.TrayIcon(), // знак в текущих цветах, как в окне
            Text = "CHIMERION: не подключено",
            ContextMenuStrip = menu,
            Visible = true,
        };
        _tray.DoubleClick += (_, _) => ShowFromTray();
        // Щелчок по уведомлению: действие, которое к нему привязано (например, открыть окно обновления)
        _tray.BalloonTipClicked += (_, _) => { var a = _balloonClick; _balloonClick = null; a?.Invoke(); };
        _tray.BalloonTipClosed += (_, _) => _balloonClick = null;
        // Щелчок левой кнопкой открывает окно (как у других программ в трее), правая — меню
        _tray.MouseClick += (_, e) => { if (e.Button == System.Windows.Forms.MouseButtons.Left) ShowFromTray(); };
        _trayTimer.Tick += async (_, _) =>
        {
            // Проверка по таймеру (по умолчанию каждые 5 минут) нужна, пока CHIMERION подключена. Без подключения
            // таймер обновляет только компактный блок, если он открыт. После выхода из программы проверок нет.
            if (DnsSwitcher.GetActive() == null && !(_compact && IsVisible)) return;
            await RefreshTrayServicesAsync();
        };
        UpdateTrayServices();
    }

    /// <summary>
    /// Ширина строк меню трея. Пункты меню WinForms ставит от левого края, надписи на 8 правее: надписи на 8 уже,
    /// а их текст на 8 левее, чтобы все начиналось с одной линии.
    /// </summary>
    private static void FixWidths(System.Windows.Forms.ToolStripItemCollection items, int width)
    {
        foreach (System.Windows.Forms.ToolStripItem i in items)
        {
            if (i is System.Windows.Forms.ToolStripMenuItem)
            {
                i.AutoSize = false;
                i.Size = new System.Drawing.Size(width, TrayScale.Px(34));
            }
            else if (i is System.Windows.Forms.ToolStripLabel)
            {
                i.AutoSize = false;
                i.Size = new System.Drawing.Size(width - TrayScale.Px(8), TrayScale.Px(32));
                i.Padding = new System.Windows.Forms.Padding(TrayScale.Px(6), TrayScale.Px(8), TrayScale.Px(12), TrayScale.Px(8)); // положение текста задает отрисовка (Tray.cs, TrayLayout), от этого отступа оно не зависит
                i.TextAlign = System.Drawing.ContentAlignment.MiddleLeft;
            }
        }
    }

    /// <summary>Окно меню ровно по ширине пунктов: без пустой полосы справа, подменю открывается вплотную.</summary>
    private static void FitMenu(System.Windows.Forms.ToolStripDropDown dd, int width)
    {
        dd.AutoSize = true;
        dd.PerformLayout();
        var h = dd.Height;
        dd.AutoSize = false;
        dd.Size = new System.Drawing.Size(width + 2, h);
    }

    /// <summary>Пункт меню трея. icon: название значка из Controls/Icon.cs, рисуется в колонке значков (Tray.cs).</summary>
    private static System.Windows.Forms.ToolStripMenuItem TrayItem(string text, Action onClick, string? icon = null)
    {
        var item = new System.Windows.Forms.ToolStripMenuItem(text) { Padding = new System.Windows.Forms.Padding(TrayScale.Px(12), TrayScale.Px(8), TrayScale.Px(12), TrayScale.Px(8)), Tag = icon };
        item.Click += (_, _) => onClick();
        return item;
    }

    /// <summary>Статус, пинг и стабильность в меню трея и подсказка при наведении.</summary>
    private void UpdateTray(DnsServer? srv, string? name)
    {
        if (_trayStatus == null || _tray == null) return;
        if (_dnsUnconfirmed) { srv = null; name = null; }
        _trayStatus.Text = _dnsUnconfirmed ? "Подключение не подтверждено" : name == null ? "Не подключено" : DnsServer.Clip(name, 26);
        _trayStatus.Tag = name == null ? "dot-off" : "dot"; // цвет текста и точки выбирает отрисовка (Tray.cs, ItemColor)
        if (_trayPing != null)
            _trayPing.SetPing(srv?.LatencyMs, srv?.LatencyMs == null ? "Пинг: —" : $"Пинг: {srv.PingText} мс");
        if (_trayStab != null)
            _trayStab.Text = srv == null ? "Стабильность: —" : $"Стабильность: {srv.Stability}";
        var tip = _dnsUnconfirmed ? "Подключение не подтверждено" : name == null ? "CHIMERION: не подключено" : $"CHIMERION: подключено, {name}";
        _tray.Text = tip.Length <= 63 ? tip : tip[..63]; // подсказка трея не длиннее 63 символов
    }

    /// <summary>Строки ИИ-сервисов: доступен или нет по последней проверке подключения.</summary>
    private void UpdateTrayServices()
    {
        if (_traySvc == null) return;
        var snap = _traySnap;
        foreach (var name in _traySvc.Names)
        {
            var svc = snap?.Services.FirstOrDefault(x => x.Name == name);
            // 0 — не проверено, 1 — доступен, 2 — недоступен
            var state = svc == null || svc.Unconfirmed ? 0 : svc.Access.StartsWith("✓") ? 1 : 2;
            _traySvc.SetState(name, state);
        }
    }

    /// <summary>Действие по щелчку на текущем уведомлении в трее. Сбрасывается, когда уведомление закрылось.</summary>
    private Action? _balloonClick;

    /// <summary>
    /// Уведомление Windows. Каждое ставит свое действие по щелчку или сбрасывает прежнее: раньше обычное уведомление
    /// оставляло действие предыдущего, и щелчок по «DNS был сброшен» открывал вопрос о смене сервера.
    /// </summary>
    private void Balloon(int ms, string title, string text, System.Windows.Forms.ToolTipIcon icon, Action? click = null)
    {
        if (_tray == null) return;
        _balloonClick = click;
        _tray.ShowBalloonTip(ms, title, text, icon);
    }

    internal void ShowFromTray()
    {
        Show();
        WindowState = WindowState.Normal;
        Activate();
        if (_compact) _ = RefreshTrayServicesAsync(); // открыли окно — сервисы проверяем заново
    }

    private void ExitFromTray()
    {
        if (_exitPromptPending) return;
        _exitRequested = true;
        Close();
    }

    /// <summary>Исходный русский текст пунктов меню трея (WinForms: Loc туда не достает).</summary>
    private readonly Dictionary<System.Windows.Forms.ToolStripItem, string> _trayRu = new();

    /// <summary>Пункты меню трея на текущем языке. Вызывается при открытии меню и при смене языка.</summary>
    private void TranslateTray()
    {
        if (_tray?.ContextMenuStrip is not { } menu) return;
        void Walk(System.Windows.Forms.ToolStripItemCollection items)
        {
            foreach (System.Windows.Forms.ToolStripItem i in items)
            {
                if (string.IsNullOrEmpty(i.Text)) { }
                else if (!_trayRu.TryGetValue(i, out var ru) || (i.Text != ru && i.Text != Loc.T(ru))) _trayRu[i] = ru = i.Text;
                if (_trayRu.TryGetValue(i, out var orig)) i.Text = Loc.T(orig);
                if (i is System.Windows.Forms.ToolStripDropDownItem dd) Walk(dd.DropDownItems);
            }
        }
        Walk(menu.Items);
    }
}
