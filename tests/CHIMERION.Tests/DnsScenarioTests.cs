using System.Net;
using System.Text.Json;
using Dnex.Models;
using Dnex.Services;

namespace Dnex.Tests;

/// <summary>Сценарные тесты меняют статические точки подмены программы, поэтому идут строго по одному.</summary>
[CollectionDefinition("scenarios", DisableParallelization = true)]
public class ScenarioCollection { }

/// <summary>
/// Модель сети Windows для скриптов DnsSwitcher. Настоящие скрипты подключения и отключения выполняются в PowerShell,
/// но команды, которые меняют сеть (Set-DnsClientServerAddress, NRPT, DoH, привязка IPv6, реестр), заменены
/// функциями с тем же именем: функции PowerShell важнее командлетов. Состояние адаптеров лежит в JSON-файле и
/// переживает запуск нескольких процессов PowerShell подряд (резервная копия, подключение, откат, отключение).
/// Настоящая сеть компьютера не меняется: кроме подмены, тесты запускаются без прав администратора.
/// </summary>
public sealed class NetSim : IDisposable
{
    public sealed class Adapter
    {
        public string name { get; set; } = "Sim-Ethernet";
        public int index { get; set; } = 12;
        public string guid { get; set; } = "{11111111-1111-1111-1111-111111111111}";
        public string status { get; set; } = "Up";
        public bool physical { get; set; } = true;
        public List<string> dhcp4 { get; set; } = new() { "192.168.1.1" };
        public List<string> dhcp6 { get; set; } = new();
        public List<string> dns4 { get; set; } = new() { "192.168.1.1" };
        public List<string> dns6 { get; set; } = new();
        public string static4 { get; set; } = "";
        public string static6 { get; set; } = "";
        public bool v6 { get; set; } = true;
        public bool failSet { get; set; }
        /// <summary>Сброс на автоматический DNS проходит, а установка статического адреса отказывает.</summary>
        public bool failSetStatic { get; set; }
        /// <summary>Драйвер молча не включает IPv6 обратно.</summary>
        public bool failV6On { get; set; }
    }

    public sealed class Rule
    {
        public string name { get; set; } = "";
        public string comment { get; set; } = "";
        public List<string> ns { get; set; } = new();
        public List<string> servers { get; set; } = new();
    }

    public sealed class Doh
    {
        public string addr { get; set; } = "";
        public string template { get; set; } = "";
    }

    public sealed class State
    {
        public List<Adapter> adapters { get; set; } = new();
        public List<Rule> nrpt { get; set; } = new();
        public List<Doh> doh { get; set; } = new();
    }

    private readonly string _file = Path.Combine(TestSetup.DataDir, $"netsim-{Guid.NewGuid():N}.json");
    private readonly Func<string, bool, Task<(int, string)>> _prevRunner = DnsSwitcher.Runner;
    private readonly Func<bool> _prevV6 = DnsSwitcher.Ipv6Internet;
    private readonly Func<Uri, IReadOnlyList<IPAddress>, string?, Action<string>, Task<DohProxySession>> _prevProxyStart = DnsSwitcher.DohProxyStart;
    private readonly Func<string, Action<string>, Task> _prevProxyStop = DnsSwitcher.DohProxyStop;
    private readonly Func<string, bool> _prevProxyRunning = DnsSwitcher.DohProxyRunning;
    private readonly Func<IReadOnlyCollection<string>, List<string>> _prevFallback = DnsSwitcher.NetworkFallbackDns;

    /// <summary>Скрипты, которые программа запускала, по порядку: резервная копия, подключение, отключение.</summary>
    public List<string> Scripts { get; } = new();

    /// <summary>Запуски DoH-прокси по порядку: настоящий порт 53 не нужен.</summary>
    internal List<DohProxySession> ProxiesStarted { get; } = new();
    /// <summary>Нужный адрес при каждом запуске: null у нового подключения, адрес записи при подъеме после перезапуска.</summary>
    internal List<string?> ProxyPreferred { get; } = new();
    /// <summary>Остановки прокси: локальные адреса.</summary>
    internal List<string> ProxiesStopped { get; } = new();
    /// <summary>Отказ запуска прокси: DoH-сервер не ответил или адрес занят.</summary>
    public bool ProxyFails { get; set; }
    /// <summary>Работающие прокси с точки зрения программы.</summary>
    internal HashSet<string> ProxiesRunning { get; } = new();
    /// <summary>Прежний DNS сети, который программа найдет для работы без нее.</summary>
    public List<string> Fallback { get; set; } = new();

    /// <summary>Перехват перед выполнением скрипта: можно бросить исключение (процесс не запустился) или зависнуть.</summary>
    public Func<string, Task>? Before { get; set; }

    public NetSim(State state)
    {
        foreach (var f in new[] { "active.json", "dns-backup.json", "ipv6-disabled.txt" })
            File.Delete(Path.Combine(TestSetup.DataDir, f));
        Save(state);
        DnsSwitcher.Ipv6Internet = () => false;
        // DoH-прокси: сценарная замена настоящего DohLocalProxy, который занимает порт 53.
        DnsSwitcher.DohProxyStart = (_, _, preferred, _) =>
        {
            if (ProxyFails) throw new DohRelayFailedException("сценарный отказ прокси");
            // Адреса как у настоящего прокси: 127.0.0.2, затем следующие свободные.
            var session = new DohProxySession(preferred ?? $"127.0.0.{2 + ProxiesStarted.Count}", 53);
            ProxiesStarted.Add(session);
            ProxyPreferred.Add(preferred);
            ProxiesRunning.Add(session.ListenAddress);
            return Task.FromResult(session);
        };
        DnsSwitcher.DohProxyStop = (address, _) =>
        {
            ProxiesStopped.Add(address);
            ProxiesRunning.Remove(address);
            return Task.CompletedTask;
        };
        DnsSwitcher.DohProxyRunning = address => ProxiesRunning.Contains(address);
        DnsSwitcher.NetworkFallbackDns = _ => Fallback.ToList();
        DnsSwitcher.Runner = async (script, _) =>
        {
            Scripts.Add(script);
            if (Before != null) await Before(script);
            return await RunReal(script);
        };
    }

    /// <summary>Скрипт вместе с подменами: для разбора сбоев вручную.</summary>
    public string WithMocks(string script) => Mocks + Environment.NewLine + script;

    /// <summary>Выполнить скрипт программы в модели сети.</summary>
    public Task<(int Code, string Output)> RunReal(string script) => DnsSwitcher.RunPsAsync(Mocks + "\n" + (NoDoh ? NoDohScript : "") + script);

    // Команд DoH «нет»: Get-Command их не находит, а прямой вызов падает так же, как на такой Windows.
    // Удалять подмены нельзя: тогда Get-Command подгрузил бы настоящий модуль DnsClient
    private const string NoDohScript = """
        foreach ($c in 'Get-DnsClientDohServerAddress', 'Add-DnsClientDohServerAddress', 'Remove-DnsClientDohServerAddress') {
          Set-Item -Path "function:\$c" -Value ([scriptblock]::Create("throw [System.Management.Automation.CommandNotFoundException]::new('Имя ""$c"" не распознано как имя командлета')")) }
        function Get-Command { [CmdletBinding()] param([Parameter(Position = 0)][string]$Name)
          if ($Name -like '*DnsClientDoh*') { return }
          Microsoft.PowerShell.Core\Get-Command @PSBoundParameters }

        """;

    /// <summary>Windows без команд DoH (Windows 10 до сборки 19628): их в системе просто нет.</summary>
    public bool NoDoh { get; init; }

    public State Load() => JsonSerializer.Deserialize<State>(File.ReadAllText(_file))!;
    public void Save(State s) => File.WriteAllText(_file, JsonSerializer.Serialize(s));
    public void Edit(Action<State> change) { var s = Load(); change(s); Save(s); }
    public Adapter this[string name] => Load().adapters.Single(a => a.name == name);

    /// <summary>DNS всех адаптеров, которые сейчас «работают»: так их видит программа через NetworkInterface.</summary>
    public List<IPAddress> CurrentDns() => Load().adapters.Where(a => a.status == "Up")
        .SelectMany(a => a.dns4.Concat(a.dns6)).Select(IPAddress.Parse).ToList();

    public void Dispose()
    {
        DnsSwitcher.Runner = _prevRunner;
        DnsSwitcher.Ipv6Internet = _prevV6;
        DnsSwitcher.DohProxyStart = _prevProxyStart;
        DnsSwitcher.DohProxyStop = _prevProxyStop;
        DnsSwitcher.DohProxyRunning = _prevProxyRunning;
        DnsSwitcher.NetworkFallbackDns = _prevFallback;
        File.Delete(_file);
        foreach (var f in new[] { "active.json", "dns-backup.json", "ipv6-disabled.txt" })
            File.Delete(Path.Combine(TestSetup.DataDir, f));
    }

    private string Mocks => """
        Import-Module Microsoft.PowerShell.Management, Microsoft.PowerShell.Utility
        # Каждая команда модулей сети (DnsClient, NetAdapter, NetTCPIP) перекрывается заглушкой, которая падает.
        # Функции важнее командлетов, поэтому команда без подмены не выполнится, даже если тесты идут с правами
        # администратора. Просто не загружать модули мало: Get-Command подгружает их и при выключенной автозагрузке
        $PSModuleAutoLoadingPreference = 'None'
        foreach ($m in 'DnsClient', 'NetAdapter', 'NetTCPIP') {
          Import-Module $m -ErrorAction Stop
          foreach ($c in (Get-Module $m).ExportedCommands.Keys) {
            Set-Item -Path "function:\$c" -Value ([scriptblock]::Create("throw 'модель сети: команда $c не подменена'")) } }
        $SimFile = '__FILE__'
        function SimLoad { Get-Content -LiteralPath $SimFile -Raw -Encoding UTF8 | ConvertFrom-Json }
        function SimSave($s) { $s | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $SimFile -Encoding UTF8 }
        function SimByIndex($s, $i) { $s.adapters | Where-Object { $_.index -eq $i } | Select-Object -First 1 }
        function SimByName($s, $n) { $s.adapters | Where-Object { $_.name -eq $n } | Select-Object -First 1 }
        function Get-NetAdapter { [CmdletBinding()] param([switch]$Physical, [switch]$IncludeHidden, [string]$Name)
          foreach ($a in (SimLoad).adapters) {
            if ($Name -and $a.name -ne $Name) { continue }
            if ($Physical -and -not $a.physical) { continue }
            [pscustomobject]@{ Name = $a.name; ifIndex = $a.index; InterfaceGuid = $a.guid; Status = $a.status } } }
        function Get-ItemProperty { [CmdletBinding()] param([Parameter(Position = 0)][string]$Path, [string]$Name)
          foreach ($a in (SimLoad).adapters) {
            if ($Path -notlike "*$($a.guid)*") { continue }
            if ($Path -like '*Tcpip6*') { if ($a.static6) { return [pscustomobject]@{ NameServer = $a.static6 } } }
            elseif ($a.static4) { return [pscustomobject]@{ NameServer = $a.static4 } } } }
        function Get-DnsClientServerAddress { [CmdletBinding()] param([int]$InterfaceIndex, [string]$AddressFamily)
          # Без InterfaceIndex, как настоящая команда: все адаптеры сразу (так отключение делает один запрос вместо запроса на каждый)
          $s = SimLoad
          $list = if ($PSBoundParameters.ContainsKey('InterfaceIndex')) { @(SimByIndex $s $InterfaceIndex) } else { @($s.adapters) }
          foreach ($a in $list) {
            if (-not $a) { continue }
            if (-not $AddressFamily -or $AddressFamily -eq 'IPv4') { [pscustomobject]@{ InterfaceIndex = $a.index; AddressFamily = 2; ServerAddresses = @($a.dns4) } }
            if (-not $AddressFamily -or $AddressFamily -eq 'IPv6') { [pscustomobject]@{ InterfaceIndex = $a.index; AddressFamily = 23; ServerAddresses = @($a.dns6) } } } }
        function Set-DnsClientServerAddress { [CmdletBinding()] param([int]$InterfaceIndex, [switch]$ResetServerAddresses, [string[]]$ServerAddresses)
          $s = SimLoad; $a = SimByIndex $s $InterfaceIndex
          if ($a.failSet) { throw "сбой установки DNS на адаптере $($a.name)" }
          if ($a.failSetStatic -and -not $ResetServerAddresses) { throw "сбой установки статического DNS на адаптере $($a.name)" }
          if ($ResetServerAddresses) { $a.dns4 = @($a.dhcp4); $a.dns6 = @($a.dhcp6); $a.static4 = ''; $a.static6 = '' }
          else {
            $v4 = @($ServerAddresses | Where-Object { $_ -notmatch ':' }); $v6 = @($ServerAddresses | Where-Object { $_ -match ':' })
            if ($v4.Count -gt 0) { $a.dns4 = $v4; $a.static4 = $v4 -join ',' }
            if ($v6.Count -gt 0) { $a.dns6 = $v6; $a.static6 = $v6 -join ',' } }
          SimSave $s }
        function Get-NetAdapterBinding { [CmdletBinding()] param([string]$Name, [string]$ComponentID)
          $a = SimByName (SimLoad) $Name; if ($a) { [pscustomobject]@{ Enabled = [bool]$a.v6 } } }
        function Disable-NetAdapterBinding { [CmdletBinding(SupportsShouldProcess)] param([string]$Name, [string]$ComponentID)
          $s = SimLoad; (SimByName $s $Name).v6 = $false; SimSave $s }
        function Enable-NetAdapterBinding { [CmdletBinding(SupportsShouldProcess)] param([string]$Name, [string]$ComponentID)
          $s = SimLoad; $a = SimByName $s $Name; if (-not $a.failV6On) { $a.v6 = $true }; SimSave $s }
        function Get-DnsClientDohServerAddress { [CmdletBinding()] param([string]$ServerAddress)
          (SimLoad).doh | Where-Object { -not $ServerAddress -or $_.addr -eq $ServerAddress } | ForEach-Object { [pscustomobject]@{ ServerAddress = $_.addr; DohTemplate = $_.template } } }
        function Add-DnsClientDohServerAddress { [CmdletBinding()] param([string]$ServerAddress, [string]$DohTemplate, $AllowFallbackToUdp, $AutoUpgrade)
          $s = SimLoad; $s.doh = @($s.doh) + @([pscustomobject]@{ addr = $ServerAddress; template = $DohTemplate }); SimSave $s; 'ok' }
        function Remove-DnsClientDohServerAddress { [CmdletBinding()] param([string]$ServerAddress)
          $s = SimLoad; $s.doh = @($s.doh | Where-Object { $_.addr -ne $ServerAddress }); SimSave $s }
        function Get-DnsClientNrptRule { [CmdletBinding()] param()
          (SimLoad).nrpt | ForEach-Object { [pscustomobject]@{ Name = $_.name; Comment = $_.comment; Namespace = $_.ns } } }
        function Add-DnsClientNrptRule { [CmdletBinding()] param([string[]]$Namespace, [string[]]$NameServers, [string]$Comment)
          $s = SimLoad; $s.nrpt = @($s.nrpt) + @([pscustomobject]@{ name = '{' + [guid]::NewGuid() + '}'; comment = $Comment; ns = @($Namespace); servers = @($NameServers) }); SimSave $s }
        function Remove-DnsClientNrptRule { [CmdletBinding(SupportsShouldProcess)] param([string]$Name, [switch]$Force)
          $s = SimLoad; $s.nrpt = @($s.nrpt | Where-Object { $_.name -ne $Name }); SimSave $s }
        function Remove-Item { [CmdletBinding()] param([Parameter(Position = 0)][string[]]$Path, [switch]$Recurse) }
        function Clear-DnsClientCache { }
        function ipconfig { }
        foreach ($c in 'Set-DnsClientServerAddress', 'Add-DnsClientNrptRule', 'Remove-DnsClientNrptRule', 'Disable-NetAdapterBinding',
                       'Enable-NetAdapterBinding', 'Add-DnsClientDohServerAddress', 'Remove-DnsClientDohServerAddress', 'Remove-Item') {
          if ((Get-Command $c).CommandType -ne 'Function') { throw "команда $c не подменена" } }
        """.Replace("__FILE__", _file.Replace("'", "''"));
}

[Collection("scenarios")]
public class DnsScenarioTests
{
    private static readonly DnsServer Server = new() { Name = "Тестовый Smart DNS", Primary = "203.0.113.10", Secondary = "203.0.113.11" };
    private static readonly string[] Ours = { "203.0.113.10", "203.0.113.11" };

    private static NetSim.State OneEthernet(Action<NetSim.Adapter>? tune = null)
    {
        var a = new NetSim.Adapter();
        tune?.Invoke(a);
        return new NetSim.State { adapters = { a } };
    }

    private static (List<string> Log, Action<string> Write) NewLog()
    {
        var log = new List<string>();
        return (log, l => { lock (log) log.Add(l); });
    }

    [Fact]
    public async Task Locked_active_file_prevents_network_changes()
    {
        using var sim = new NetSim(OneEthernet());
        var path = Path.Combine(TestSetup.DataDir, "active.json");
        File.WriteAllText(path, "null");
        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            await Assert.ThrowsAsync<IOException>(() => DnsSwitcher.ApplyAsync(Server, new AppSettings(), _ => { }));
            Assert.DoesNotContain(sim.Scripts, script => script.Contains("$ifs ="));
            Assert.Equal(new[] { "192.168.1.1" }, sim["Sim-Ethernet"].dns4);
        }
    }
    [Fact]
    public async Task No_suitable_adapter_is_an_error_not_connected()
    {
        // Аудит DNS-07: интернет только через виртуальный адаптер (мост, Hyper-V) — подключение не изображается
        var st = OneEthernet();
        st.adapters[0].physical = false;
        st.adapters[0].name = "vEthernet (Внешний)";
        using var sim = new NetSim(st);
        var (log, write) = NewLog();
        await Assert.ThrowsAnyAsync<Exception>(() => DnsSwitcher.ApplyAsync(Server, new AppSettings(), write));
        Assert.Contains(log, l => l.Contains("Не найден включенный сетевой адаптер"));
        Assert.DoesNotContain(log, l => l.Contains("Адаптер: "));
        Assert.Null(DnsSwitcher.GetActive());
        Assert.Equal(new[] { "192.168.1.1" }, sim["vEthernet (Внешний)"].dns4);
        Assert.Empty(sim.Load().nrpt);
    }

    [Fact]
    public async Task Disconnect_keeps_system_doh_entries_and_removes_only_added()
    {
        // Аудит DNS-01: встроенная запись Windows для адреса сервера остается, добавленная программой удаляется
        using var sim = new NetSim(OneEthernet());
        sim.Edit(s => s.doh.Add(new NetSim.Doh { addr = "203.0.113.10", template = "https://system.example/dns-query" }));
        var server = new DnsServer { Name = "DoH-сервер", Primary = "203.0.113.10", Secondary = "203.0.113.11", DohUrl = "https://doh.example/dns-query" };
        var (_, write) = NewLog();

        await DnsSwitcher.ApplyAsync(server, new AppSettings(), write);
        Assert.Contains(sim.Load().doh, d => d.addr == "203.0.113.11");
        Assert.Equal(new[] { "203.0.113.11" }, DnsSwitcher.GetActive()!.DohAddedFor);

        await DnsSwitcher.RestoreAsync(write);
        var left = sim.Load().doh;
        Assert.Contains(left, d => d.addr == "203.0.113.10" && d.template == "https://system.example/dns-query");
        Assert.DoesNotContain(left, d => d.addr == "203.0.113.11");
    }

    [Fact]
    public async Task Connect_and_disconnect_return_dhcp()
    {
        using var sim = new NetSim(OneEthernet());
        var (log, write) = NewLog();

        await DnsSwitcher.ApplyAsync(Server, new AppSettings(), write);
        Assert.Equal(Ours, sim["Sim-Ethernet"].dns4);
        Assert.NotNull(DnsSwitcher.GetActive());

        await DnsSwitcher.RestoreAsync(write);
        Assert.Equal(new[] { "192.168.1.1" }, sim["Sim-Ethernet"].dns4);
        Assert.Equal("", sim["Sim-Ethernet"].static4);
        Assert.Null(DnsSwitcher.GetActive());
        Assert.False(File.Exists(Path.Combine(TestSetup.DataDir, "dns-backup.json")));
    }

    // DoH-ссылка без IP на Windows без системного DoH: DNS обслуживает прокси внутри программы,
    // поэтому сервер подключается, а не отвергается с ошибкой.
    [Fact]
    public async Task Doh_only_server_on_windows_without_doh_uses_local_proxy()
    {
        using var sim = new NetSim(OneEthernet()) { NoDoh = true };
        // Адрес DoH с токеном: прокси получает его целиком, а в журнал он попадать не должен.
        var server = new DnsServer { Name = "DoH", DohUrl = "https://203.0.113.5:8443/dns-query/secret-token" };
        var (log, write) = NewLog();

        await DnsSwitcher.ApplyAsync(server, new AppSettings(), write);

        var proxy = Assert.Single(sim.ProxiesStarted);
        Assert.Equal(new[] { proxy.ListenAddress }, sim["Sim-Ethernet"].dns4);
        var active = DnsSwitcher.GetActive();
        Assert.NotNull(active);
        Assert.Equal(proxy.ListenAddress, active!.ProxyListen);
        Assert.Equal(new[] { "203.0.113.5" }, active.ProxyBootstrap);
        Assert.Contains(log, line => line.Contains("DoH-прокси программы"));
        Assert.DoesNotContain(log, line => line.Contains("secret-token") || line.Contains("dns-query"));

        await DnsSwitcher.RestoreAsync(write);
        Assert.Equal(new[] { "192.168.1.1" }, sim["Sim-Ethernet"].dns4);
        Assert.Contains(proxy.ListenAddress, sim.ProxiesStopped);
        Assert.Null(DnsSwitcher.GetActive());
        Assert.False(File.Exists(Path.Combine(TestSetup.DataDir, "dns-backup.json")));
    }

    [Fact]
    public async Task Proxy_keeps_network_dns_behind_it_for_when_the_program_is_closed()
    {
        using var sim = new NetSim(OneEthernet()) { NoDoh = true, Fallback = new() { "192.168.1.1" } };
        var server = new DnsServer { Name = "DoH", DohUrl = "https://203.0.113.5/dns-query/secret-token" };
        var (log, write) = NewLog();

        await DnsSwitcher.ApplyAsync(server, new AppSettings(), write);

        var proxy = Assert.Single(sim.ProxiesStarted);
        Assert.Equal(new[] { proxy.ListenAddress, "192.168.1.1" }, sim["Sim-Ethernet"].dns4);
        // Сторож считает своими оба адреса, а отключение не считает прежний DNS сети нашим
        Assert.Equal(new[] { proxy.ListenAddress, "192.168.1.1" }, DnsSwitcher.GetActive()!.OnAdapters);
        await DnsSwitcher.RestoreAsync(write);
        Assert.Equal(new[] { "192.168.1.1" }, sim["Sim-Ethernet"].dns4);
        Assert.Equal("", sim["Sim-Ethernet"].static4);
    }

    [Fact]
    public async Task Proxy_with_network_dns_behind_it_pins_ai_domains_to_the_proxy()
    {
        // Windows шлет запрос второму DNS, если прокси ответил дольше секунды, и потом держится за роутер: домены ИИ
        // получали настоящие адреса мимо сервера («DNS сменился, но адреса ИИ не подменяются»). Правило NRPT это закрывает
        using var sim = new NetSim(OneEthernet()) { NoDoh = true, Fallback = new() { "192.168.1.254" } };
        var server = new DnsServer { Name = "DoH", DohUrl = "https://203.0.113.5/dns-query/secret-token" };
        var (log, write) = NewLog();

        await DnsSwitcher.ApplyAsync(server, new AppSettings(), write);

        var proxy = Assert.Single(sim.ProxiesStarted);
        var rule = Assert.Single(sim.Load().nrpt);
        Assert.Equal(SplitDns.RuleComment, rule.comment);
        Assert.Equal(new[] { proxy.ListenAddress }, rule.servers);       // только прокси, не роутер
        Assert.Contains("chatgpt.com", rule.ns);
        Assert.Contains(".claude.ai", rule.ns);
        Assert.Contains("gemini.google.com", rule.ns.Concat(rule.ns.Select(n => n.TrimStart('.'))));
        Assert.Contains("geminiweb-pa.clients6.google.com", rule.ns);           // сеанс веб-чата Gemini
        Assert.Contains("robinfrontend-pa.googleapis.com", rule.ns);            // приложение Gemini на Android
        Assert.DoesNotContain("googleapis.com", rule.ns);                       // общий домен Google целиком не отправляем
        var active = DnsSwitcher.GetActive()!;
        Assert.True(active.ProxyNrpt);
        Assert.True(active.UsesNrpt);
        Assert.False(active.Split);
        // Адреса на адаптерах те же, что и раньше: прокси и прежний DNS для сайтов, пока программа закрыта
        Assert.Equal(new[] { proxy.ListenAddress, "192.168.1.254" }, sim["Sim-Ethernet"].dns4);
        // Правило пропало (его сняла другая программа): сторож считает это сбросом
        Assert.True(ConnectionMonitor.NeedsRestore(active, sim.CurrentDns(), rulesPresent: false, out var lost));
        Assert.True(lost);
        Assert.False(ConnectionMonitor.NeedsRestore(active, sim.CurrentDns(), rulesPresent: true, out _));

        await DnsSwitcher.RestoreAsync(write);
        Assert.Empty(sim.Load().nrpt);                                    // отключение снимает правило
    }

    [Fact]
    public void Watchdog_returns_to_the_chosen_server_only_after_it_answers_in_a_row()
    {
        // Сторож ушел с выбранного сервера на замену. Возврат только после PreferredChecks ответов подряд:
        // одна неудача начинает счет заново, чтобы не прыгать на сервер, который отвечает через раз
        var m = new ConnectionMonitor();
        for (int i = 0; i < ConnectionMonitor.PreferredChecks - 1; i++) Assert.False(m.PreferredAnswers(true));
        Assert.False(m.PreferredAnswers(false));
        for (int i = 0; i < ConnectionMonitor.PreferredChecks - 1; i++) Assert.False(m.PreferredAnswers(true));
        Assert.True(m.PreferredAnswers(true));
        // После возврата счет сброшен
        Assert.False(m.PreferredAnswers(true));
        m.ForgetPreferred();
        for (int i = 0; i < ConnectionMonitor.PreferredChecks - 1; i++) Assert.False(m.PreferredAnswers(true));
        Assert.True(m.PreferredAnswers(true));
    }

    [Fact]
    public void Address_without_substitution_while_server_substitutes_is_a_bypass_not_a_dead_server()
    {
        var proxy = new[] { IPAddress.Parse("31.58.234.173") };
        // Windows получила настоящий адрес, а сервер напрямую отвечает адресом прокси: запрос ушел мимо сервера
        Assert.True(ConnectionMonitor.Bypassed("104.18.33.45", proxy));
        // Сервер сам отвечает тем же настоящим адресом: подмену перестал делать сервер
        Assert.False(ConnectionMonitor.Bypassed("104.18.33.45", new[] { IPAddress.Parse("104.18.33.45") }));
        // Сервер не ответил или адреса нет: обходом это не считаем
        Assert.False(ConnectionMonitor.Bypassed("104.18.33.45", Array.Empty<IPAddress>()));
        Assert.False(ConnectionMonitor.Bypassed("не резолвится", proxy));
    }

    [Fact]
    public void Connection_made_before_the_rules_existed_is_reconnected()
    {
        // Подключились на 0.1.130 и обновились, не переподключаясь: в записи нет ProxyNrpt, правил нет.
        // Запись сама говорит, что правила нужны, и проверка при запуске и сторож ставят подключение заново
        var old = new DnsSwitcher.ActiveConnection
        {
            ServerId = Guid.NewGuid(), Name = "CHIMERION DNS", Addresses = { "127.0.0.2", "192.168.1.254" },
            ProxyListen = "127.0.0.2", ProxyFallback = { "192.168.1.254" },
        };
        Assert.False(old.ProxyNrpt);
        Assert.True(old.NeedsProxyNrpt);
        Assert.True(old.UsesNrpt);
        var current = new List<IPAddress> { IPAddress.Parse("127.0.0.2"), IPAddress.Parse("192.168.1.254") };
        Assert.True(ConnectionMonitor.NeedsRestore(old, current, rulesPresent: false, out var lost));
        Assert.True(lost);
        Assert.False(ConnectionMonitor.NeedsRestore(old, current, rulesPresent: true, out _));
        // Прокси без прежнего DNS сети и обычное подключение правил не требуют
        var plainProxy = new DnsSwitcher.ActiveConnection { ServerId = Guid.NewGuid(), Name = "x", Addresses = { "127.0.0.2" }, ProxyListen = "127.0.0.2" };
        Assert.False(plainProxy.UsesNrpt);
        var plain = new DnsSwitcher.ActiveConnection { ServerId = Guid.NewGuid(), Name = "y", Addresses = { "203.0.113.10" } };
        Assert.False(plain.UsesNrpt);
        Assert.False(ConnectionMonitor.NeedsRestore(plain, new List<IPAddress> { IPAddress.Parse("203.0.113.10") }, rulesPresent: false, out _));
    }

    [Fact]
    public async Task Proxy_without_network_dns_needs_no_rules()
    {
        // Прежнего DNS сети нет: на адаптере только прокси, переключаться Windows некуда
        using var sim = new NetSim(OneEthernet()) { NoDoh = true };
        var server = new DnsServer { Name = "DoH", DohUrl = "https://203.0.113.5/dns-query/secret-token" };
        var (_, write) = NewLog();

        await DnsSwitcher.ApplyAsync(server, new AppSettings(), write);

        Assert.Empty(sim.Load().nrpt);
        Assert.False(DnsSwitcher.GetActive()!.ProxyNrpt);
        await DnsSwitcher.RestoreAsync(write);
    }

    [Fact]
    public async Task Proxy_that_did_not_start_leaves_network_untouched()
    {
        using var sim = new NetSim(OneEthernet()) { NoDoh = true, ProxyFails = true };
        var server = new DnsServer { Name = "DoH", DohUrl = "https://203.0.113.5/dns-query/secret-token" };
        var (log, write) = NewLog();

        await Assert.ThrowsAsync<DohRelayFailedException>(() => DnsSwitcher.ApplyAsync(server, new AppSettings(), write));

        Assert.Equal(new[] { "192.168.1.1" }, sim["Sim-Ethernet"].dns4);
        Assert.Empty(sim.ProxiesStarted);
        Assert.Null(DnsSwitcher.GetActive());
        Assert.False(File.Exists(Path.Combine(TestSetup.DataDir, "dns-backup.json")));
        Assert.DoesNotContain(log, line => line.Contains("secret-token"));
    }

    [Fact]
    public async Task Switching_between_doh_links_starts_new_proxy_and_stops_old()
    {
        using var sim = new NetSim(OneEthernet()) { NoDoh = true, Fallback = new() { "192.168.1.1" } };
        var (log, write) = NewLog();
        var first = new DnsServer { Name = "Первый", DohUrl = "https://203.0.113.5/dns-query/one" };
        var second = new DnsServer { Name = "Второй", DohUrl = "https://203.0.113.6/dns-query/two" };

        await DnsSwitcher.ApplyAsync(first, new AppSettings(), write);
        var proxyOne = Assert.Single(sim.ProxiesStarted);
        await DnsSwitcher.ApplyAsync(second, new AppSettings(), write);

        Assert.Equal(2, sim.ProxiesStarted.Count);
        var proxyTwo = sim.ProxiesStarted[1];
        Assert.NotEqual(proxyOne.ListenAddress, proxyTwo.ListenAddress);
        Assert.Contains(proxyOne.ListenAddress, sim.ProxiesStopped);
        Assert.Equal(new[] { proxyTwo.ListenAddress, "192.168.1.1" }, sim["Sim-Ethernet"].dns4);
        Assert.Equal(proxyTwo.ListenAddress, DnsSwitcher.GetActive()!.ProxyListen);
        Assert.DoesNotContain(log, line => line.Contains("dns-query"));
    }

    [Fact]
    public async Task Reconnect_with_the_same_doh_link_keeps_the_running_proxy()
    {
        using var sim = new NetSim(OneEthernet()) { NoDoh = true };
        DnsSwitcher.DohProxyStart = (_, _, _, _) =>
        {
            sim.ProxiesRunning.Add("127.0.0.2");
            return Task.FromResult(new DohProxySession("127.0.0.2", 53));
        };
        var (_, write) = NewLog();
        var server = new DnsServer { Name = "DoH", DohUrl = "https://203.0.113.5/dns-query/one" };

        await DnsSwitcher.ApplyAsync(server, new AppSettings(), write);
        await DnsSwitcher.ApplyAsync(server, new AppSettings(), write);

        Assert.Empty(sim.ProxiesStopped);
        Assert.Contains("127.0.0.2", sim.ProxiesRunning);
    }

    [Fact]
    public async Task Declined_uac_stops_only_the_new_proxy_and_keeps_previous_connection()
    {
        using var sim = new NetSim(OneEthernet()) { NoDoh = true };
        var (_, write) = NewLog();
        await DnsSwitcher.ApplyAsync(new DnsServer { Name = "Первый", DohUrl = "https://203.0.113.5/dns-query/one" }, new AppSettings(), write);
        var first = Assert.Single(sim.ProxiesStarted).ListenAddress;

        sim.Before = script => script.Contains("Set-DnsClientServerAddress") ? throw new UacDeclinedException() : Task.CompletedTask;
        await Assert.ThrowsAsync<UacDeclinedException>(() => DnsSwitcher.ApplyAsync(
            new DnsServer { Name = "Второй", DohUrl = "https://203.0.113.6/dns-query/two" }, new AppSettings(), write));

        var second = sim.ProxiesStarted[1].ListenAddress;
        Assert.Equal(new[] { second }, sim.ProxiesStopped);
        Assert.Contains(first, sim.ProxiesRunning);
        Assert.Equal(first, DnsSwitcher.GetActive()!.ProxyListen);
    }

    [Fact]
    public async Task Proxy_comes_back_on_its_address_after_program_restart()
    {
        using var sim = new NetSim(OneEthernet()) { NoDoh = true };
        var (_, write) = NewLog();
        await DnsSwitcher.ApplyAsync(new DnsServer { Name = "DoH", DohUrl = "https://203.0.113.5/dns-query/secret-token" }, new AppSettings(), write);
        var active = DnsSwitcher.GetActive()!;
        Assert.DoesNotContain("secret-token", File.ReadAllText(Path.Combine(TestSetup.DataDir, "active.json")));

        // Работает: второй раз не запускается
        Assert.True(await DnsSwitcher.EnsureProxyAsync(active, write));
        Assert.Single(sim.ProxiesStarted);

        // Программу перезапустили: прокси поднимается на том же адресе
        sim.ProxiesRunning.Clear();
        Assert.True(await DnsSwitcher.EnsureProxyAsync(active, write));
        Assert.Equal(2, sim.ProxiesStarted.Count);
        Assert.Equal(active.ProxyListen, sim.ProxyPreferred[1]);

        // Адрес занят другой программой: подключение нужно поставить заново
        sim.ProxiesRunning.Clear();
        sim.ProxyFails = true;
        Assert.False(await DnsSwitcher.EnsureProxyAsync(active, write));

        // Обычное подключение прокси не касается
        Assert.True(await DnsSwitcher.EnsureProxyAsync(new DnsSwitcher.ActiveConnection { Addresses = new() { "203.0.113.5" } }, write));
    }

    [Fact]
    public async Task Proxy_record_without_endpoint_asks_to_reconnect()
    {
        using var sim = new NetSim(OneEthernet()) { NoDoh = true };
        var active = new DnsSwitcher.ActiveConnection { Addresses = new() { "127.0.0.2" }, ProxyListen = "127.0.0.2", ProxyBootstrap = new() { "203.0.113.5" } };
        Assert.False(await DnsSwitcher.EnsureProxyAsync(active, _ => { }));
        Assert.Empty(sim.ProxiesStarted);
    }

    [Fact]
    public async Task Windows_without_doh_commands_can_connect_and_disconnect()
    {
        // Журнал пользователя: на его Windows нет Remove-DnsClientDohServerAddress, и отключение падало
        // «Имя ... не распознано как имя командлета», запись о подключении оставалась, сторож подключал снова
        using var sim = new NetSim(OneEthernet(a => { a.static4 = "127.0.0.1"; a.dns4 = new() { "127.0.0.1" }; })) { NoDoh = true };
        var dohServer = new DnsServer { Name = "DoH", Primary = "203.0.113.7", DohUrl = "https://203.0.113.5/dns-query" };
        var (log, write) = NewLog();
        await DnsSwitcher.ApplyAsync(dohServer, new AppSettings(), write);
        Assert.Equal(new[] { "127.0.0.2" }, sim["Sim-Ethernet"].dns4);
        Assert.Contains(log, l => l.Contains("не поддерживает системный DoH"));

        await DnsSwitcher.RestoreAsync(write);
        Assert.Equal(new[] { "127.0.0.1" }, sim["Sim-Ethernet"].dns4);
        Assert.Null(DnsSwitcher.GetActive());
        Assert.DoesNotContain(log, l => l.Contains("не распознано"));
    }

    [Fact]
    public async Task Emergency_reset_restores_original_static_ipv4_and_ipv6()
    {
        using var sim = new NetSim(OneEthernet(a =>
        {
            a.static4 = "198.51.100.9"; a.dns4 = new() { a.static4 };
            a.static6 = "2001:db8::53"; a.dns6 = new() { a.static6 };
        }));
        await DnsSwitcher.ApplyAsync(Server, new AppSettings(), _ => { });
        sim.Edit(state => { state.adapters[0].dns6 = new() { "2001:db8::10" }; state.adapters[0].static6 = "2001:db8::10"; });
        var appData = Path.Combine(Path.GetTempPath(), $"chimerion-reset-{Guid.NewGuid():N}");
        var dnex = Directory.CreateDirectory(Path.Combine(appData, "DNEX")).FullName;
        foreach (var f in new[] { "active.json", "dns-backup.json", "ipv6-disabled.txt" })
            if (File.Exists(Path.Combine(TestSetup.DataDir, f))) File.Copy(Path.Combine(TestSetup.DataDir, f), Path.Combine(dnex, f));
        try
        {
            var (code, output) = await sim.RunReal($"$env:APPDATA = '{appData.Replace("'", "''")}'\n" + File.ReadAllText(RepoFile("reset-dns.ps1")));
            Assert.True(code == 0, $"код {code}: {output}");
            Assert.Equal("198.51.100.9", sim["Sim-Ethernet"].static4);
            Assert.Equal("2001:db8::53", sim["Sim-Ethernet"].static6);
            Assert.Equal(new[] { "2001:db8::53" }, sim["Sim-Ethernet"].dns6);
        }
        finally { Directory.Delete(appData, true); }
    }

    [Fact]
    public async Task Emergency_reset_keeps_own_static_dns_that_was_behind_the_proxy()
    {
        // Аудит DNS-09: статический DNS человека становится «прежним DNS сети» за прокси; аварийный сброс выкидывал его
        using var sim = new NetSim(OneEthernet(a => { a.static4 = "198.51.100.9"; a.dns4 = new() { a.static4 }; }))
            { NoDoh = true, Fallback = new() { "198.51.100.9" } };
        var server = new DnsServer { Name = "DoH", DohUrl = "https://203.0.113.5/dns-query/secret-token" };
        await DnsSwitcher.ApplyAsync(server, new AppSettings(), _ => { });
        Assert.Contains("198.51.100.9", DnsSwitcher.GetActive()!.ProxyFallback);
        var appData = Path.Combine(Path.GetTempPath(), $"chimerion-reset-{Guid.NewGuid():N}");
        var dnex = Directory.CreateDirectory(Path.Combine(appData, "DNEX")).FullName;
        foreach (var f in new[] { "active.json", "dns-backup.json", "ipv6-disabled.txt" })
            if (File.Exists(Path.Combine(TestSetup.DataDir, f))) File.Copy(Path.Combine(TestSetup.DataDir, f), Path.Combine(dnex, f));
        try
        {
            var (code, output) = await sim.RunReal($"$env:APPDATA = '{appData.Replace("'", "''")}'\n" + File.ReadAllText(RepoFile("reset-dns.ps1")));
            Assert.True(code == 0, $"код {code}: {output}");
            Assert.Equal("198.51.100.9", sim["Sim-Ethernet"].static4);
            Assert.Equal(new[] { "198.51.100.9" }, sim["Sim-Ethernet"].dns4);
        }
        finally { Directory.Delete(appData, true); }
    }

    [Fact]
    public async Task Emergency_reset_works_without_doh_commands()
    {
        using var sim = new NetSim(OneEthernet()) { NoDoh = true };
        var (_, write) = NewLog();
        await DnsSwitcher.ApplyAsync(Server, new AppSettings(), write);
        var appData = Path.Combine(Path.GetTempPath(), $"chimerion-reset-{Guid.NewGuid():N}");
        var dnex = Directory.CreateDirectory(Path.Combine(appData, "DNEX")).FullName;
        foreach (var f in new[] { "active.json", "dns-backup.json" }) File.Copy(Path.Combine(TestSetup.DataDir, f), Path.Combine(dnex, f));
        try
        {
            var (code, output) = await sim.RunReal($"$env:APPDATA = '{appData.Replace("'", "''")}'\n" + File.ReadAllText(RepoFile("reset-dns.ps1")));
            Assert.True(code == 0, $"код {code}: {output}");
            Assert.Equal(new[] { "192.168.1.1" }, sim["Sim-Ethernet"].dns4);
        }
        finally { Directory.Delete(appData, true); }
    }

    [Fact]
    public async Task Disconnect_returns_original_static_dns()
    {
        using var sim = new NetSim(OneEthernet(a => { a.static4 = "77.88.8.8"; a.dns4 = new() { "77.88.8.8" }; }));
        var (_, write) = NewLog();
        await DnsSwitcher.ApplyAsync(Server, new AppSettings(), write);
        await DnsSwitcher.RestoreAsync(write);
        Assert.Equal(new[] { "77.88.8.8" }, sim["Sim-Ethernet"].dns4);
        Assert.Equal("77.88.8.8", sim["Sim-Ethernet"].static4);
    }

    // Сброс на автоматический DNS прошел, а прежний статический адрес Windows не приняла: это не «восстановлено»,
    // иначе копия удаляется, и адрес пользователя пропадает насовсем.
    [Fact]
    public async Task Disconnect_keeps_backup_when_original_static_dns_is_not_restored()
    {
        using var sim = new NetSim(OneEthernet(a => { a.static4 = "77.88.8.8"; a.dns4 = new() { "77.88.8.8" }; }));
        var (log, write) = NewLog();
        await DnsSwitcher.ApplyAsync(Server, new AppSettings(), write);
        sim.Edit(s => s.adapters[0].failSetStatic = true);

        await DnsSwitcher.RestoreAsync(write);

        Assert.Contains(log, l => l.Contains("Исходный DNS не вернулся"));
        Assert.DoesNotContain(log, l => l.Contains("Отключено: исходные настройки DNS восстановлены"));
        Assert.True(File.Exists(Path.Combine(TestSetup.DataDir, "dns-backup.json")));
        Assert.Null(DnsSwitcher.GetActive());

        // После исправления отказа повторное отключение возвращает адрес и только тогда убирает копию
        sim.Edit(s => s.adapters[0].failSetStatic = false);
        await DnsSwitcher.RestoreAsync(write);
        Assert.Equal("77.88.8.8", sim["Sim-Ethernet"].static4);
        Assert.False(File.Exists(Path.Combine(TestSetup.DataDir, "dns-backup.json")));
    }

    [Fact]
    public async Task Missing_static_dns_survives_startup_and_an_absent_adapter()
    {
        using var sim = new NetSim(OneEthernet(a => { a.static4 = "192.0.2.55"; a.dns4 = new() { a.static4 }; }));
        await DnsSwitcher.ApplyAsync(Server, new AppSettings(), _ => { });
        sim.Edit(s => s.adapters[0].failSetStatic = true);
        await Assert.ThrowsAsync<DnsRestoreIncompleteException>(() => DnsSwitcher.RestoreCheckedAsync(_ => { }));

        var state = StartupCheck.Current(Array.Empty<Dnex.Services.Tools.Tool>());
        var issues = StartupCheck.Inspect(state);
        Assert.Contains(StartupIssue.DnsNotRestored, issues);
        Assert.DoesNotContain(StartupIssue.StaleBackup, issues);
        DnsSwitcher.DropStaleBackup();
        Assert.True(DnsSwitcher.BackupExists);

        var adapter = sim.Load().adapters.Single();
        sim.Edit(s => s.adapters.Clear());
        Assert.False(await DnsSwitcher.RestoreAsync(_ => { }));
        Assert.True(DnsSwitcher.RestorePending);
        adapter.failSetStatic = false;
        sim.Edit(s => s.adapters.Add(adapter));
        await DnsSwitcher.RestoreCheckedAsync(_ => { });
        Assert.Equal("192.0.2.55", sim["Sim-Ethernet"].static4);
        Assert.False(DnsSwitcher.BackupExists);
    }

    [Fact]
    public async Task Watchdog_detects_reset_on_only_one_simulated_adapter()
    {
        using var sim = new NetSim(new NetSim.State
        {
            adapters = { new NetSim.Adapter(), new NetSim.Adapter { name = "Sim-WiFi", index = 15, guid = "{22222222-2222-2222-2222-222222222222}" } },
        });
        await DnsSwitcher.ApplyAsync(Server, new AppSettings(), _ => { });
        sim.Edit(state => state.adapters[1].dns4 = new() { "192.0.2.53" });
        var groups = sim.Load().adapters.Select(a => (IReadOnlyCollection<IPAddress>)a.dns4.Concat(a.dns6).Select(IPAddress.Parse).ToList()).ToList();
        var result = await new ConnectionMonitor().TickAsync(DnsSwitcher.GetActive()!, true, sim.CurrentDns(), true,
            () => Task.FromResult(true), adapters: groups);
        Assert.Equal(ConnectionMonitor.Verdict.Restore, result);
        await DnsSwitcher.RestoreAsync(_ => { });
        Assert.All(sim.Load().adapters, adapter => Assert.Equal(new[] { "192.168.1.1" }, adapter.dns4));
    }

    [Fact]
    public async Task Failed_dns_change_rolls_back_every_adapter()
    {
        // Первый адаптер DNS принял, на втором Windows отказала: первый тоже должен вернуться к исходным
        using var sim = new NetSim(new NetSim.State
        {
            adapters =
            {
                new NetSim.Adapter(),
                new NetSim.Adapter { name = "Sim-WiFi", index = 15, guid = "{22222222-2222-2222-2222-222222222222}", failSet = true },
            },
        });
        sim.Before = script =>
        {
            // Откат должен пройти, хотя адаптер все еще сбоит: отключение сбрасывает DNS тем же командлетом
            if (script.Contains("-ResetServerAddresses")) sim.Edit(s => s.adapters[1].failSet = false);
            return Task.CompletedTask;
        };
        var (log, write) = NewLog();

        await Assert.ThrowsAsync<InvalidOperationException>(() => DnsSwitcher.ApplyAsync(Server, new AppSettings(), write));

        Assert.Contains(log, l => l.Contains("возвращаю исходные настройки DNS"));
        Assert.All(sim.Load().adapters, a => Assert.Equal(new[] { "192.168.1.1" }, a.dns4));
        Assert.Null(DnsSwitcher.GetActive());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Denied_launch_keeps_previous_dns_without_another_elevation(bool switching)
    {
        using var sim = new NetSim(OneEthernet());
        if (switching) await DnsSwitcher.ApplyAsync(Server, new AppSettings(), _ => { });
        var before = sim.CurrentDns();
        var denied = 0;
        sim.Before = script =>
        {
            if (script.Contains("Clear-DnsClientCache"))
            {
                denied++;
                throw new System.ComponentModel.Win32Exception(5);
            }
            return Task.CompletedTask;
        };
        var next = new DnsServer { Name = "Другой", Primary = "203.0.113.42" };
        await Assert.ThrowsAsync<PowerShellDeniedException>(() => DnsSwitcher.ApplyAsync(next, new AppSettings(), _ => { }));
        Assert.Equal(1, denied);
        Assert.Equal(before, sim.CurrentDns());
        Assert.Equal(switching ? Server.Id : (Guid?)null, DnsSwitcher.GetActive()?.ServerId);
    }

    [Fact]
    public async Task Failed_change_and_denied_restore_keep_only_recovery_state()
    {
        using var sim = new NetSim(OneEthernet(a => a.failSet = true));
        sim.Before = script => script.Contains("-ResetServerAddresses")
            ? throw new System.ComponentModel.Win32Exception(5)
            : Task.CompletedTask;
        await Assert.ThrowsAsync<PowerShellDeniedException>(() => DnsSwitcher.ApplyAsync(Server, new AppSettings(), _ => { }));
        var pending = DnsSwitcher.GetActive()!;
        Assert.True(pending.Pending);
        Assert.False(await DnsSwitcher.IsAppliedAsync(pending));
        Assert.True(DnsSwitcher.BackupExists);
        sim.Before = null;
        sim.Edit(s => s.adapters[0].failSet = false);
        await DnsSwitcher.RestoreAsync(_ => { });
        Assert.Null(DnsSwitcher.GetActive());
    }

    [Fact]
    public async Task Read_timeout_does_not_attempt_a_change()
    {
        using var sim = new NetSim(OneEthernet());
        DnsSwitcher.Runner = (_, elevated) =>
        {
            Assert.False(elevated);
            return Task.FromResult((-1, "Timeout"));
        };
        await Assert.ThrowsAsync<TimeoutException>(() => DnsSwitcher.ApplyAsync(Server, new AppSettings(), _ => { }));
        Assert.Null(DnsSwitcher.GetActive());
        Assert.False(DnsSwitcher.BackupExists);
    }

    [Fact]
    public async Task PowerShell_that_did_not_start_rolls_back()
    {
        // Так выглядел сбой из журнала: процесс PowerShell не запустился (слишком длинная командная строка)
        using var sim = new NetSim(OneEthernet());
        sim.Before = script => script.Contains("Clear-DnsClientCache") && script.Contains("$ifs =")
            ? throw new System.ComponentModel.Win32Exception(206, "Имя файла или его расширение имеет слишком большую длину")
            : Task.CompletedTask;
        var (log, write) = NewLog();

        await Assert.ThrowsAsync<System.ComponentModel.Win32Exception>(() => DnsSwitcher.ApplyAsync(Server, new AppSettings(), write));

        Assert.Contains(log, l => l.Contains("Отключено: исходные настройки DNS восстановлены"));
        Assert.Equal(new[] { "192.168.1.1" }, sim["Sim-Ethernet"].dns4);
        Assert.Null(DnsSwitcher.GetActive());
    }

    [Fact]
    public async Task App_killed_during_change_can_still_disconnect()
    {
        // Программу закрыли, пока скрипт менял DNS: вывод скрипта так и не прочитан. При следующем запуске
        // запись о подключении уже на диске, и отключение возвращает исходные DNS
        using var sim = new NetSim(OneEthernet(a => a.dns6 = new() { "fd00::1" }));
        var hang = new TaskCompletionSource();
        var applied = new TaskCompletionSource();
        sim.Before = async script =>
        {
            if (!script.Contains("$ifs =")) return;
            await sim.RunReal(script);
            applied.SetResult();
            await hang.Task; // процесс «убит»: ответа программа не дождется
        };
        var (_, write) = NewLog();
        _ = DnsSwitcher.ApplyAsync(Server, new AppSettings(), write);
        await applied.Task.WaitAsync(TimeSpan.FromSeconds(60));

        Assert.Equal(Ours, sim["Sim-Ethernet"].dns4);
        Assert.False(sim["Sim-Ethernet"].v6); // IPv6 выключен, но программа об этом не узнала
        Assert.Equal(Ours, DnsSwitcher.GetActive()!.Addresses);
        Assert.Empty(DnsSwitcher.GetActive()!.Ipv6Disabled);

        sim.Before = null;
        await DnsSwitcher.RestoreAsync(write);
        Assert.Equal(new[] { "192.168.1.1" }, sim["Sim-Ethernet"].dns4);
        Assert.True(sim["Sim-Ethernet"].v6); // вернулся по файлу ipv6-disabled.txt
        Assert.Null(DnsSwitcher.GetActive());
    }

    /// <summary>Подключение «упало» прямо перед запуском скрипта или после него: процесс не дождался ответа.</summary>
    private static async Task KillDuring(NetSim sim, Func<string, Task> beforeDeath)
    {
        var hang = new TaskCompletionSource();
        var reached = new TaskCompletionSource();
        sim.Before = async script =>
        {
            if (!script.Contains("$ifs =")) return;
            await beforeDeath(script);
            reached.SetResult();
            await hang.Task;
        };
        var (_, write) = NewLog();
        _ = DnsSwitcher.ApplyAsync(Server, new AppSettings(), write);
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(60));
        sim.Before = null;
    }

    [Fact]
    public async Task Crash_after_backup_before_any_change_recovers_cleanly()
    {
        using var sim = new NetSim(OneEthernet(a => { a.static4 = "9.9.9.9"; a.dns4 = new() { "9.9.9.9" }; }));
        await KillDuring(sim, _ => Task.CompletedTask);
        Assert.True(DnsSwitcher.BackupExists);
        Assert.NotNull(DnsSwitcher.GetActive());

        var (_, write) = NewLog();
        await DnsSwitcher.RestoreAsync(write);
        Assert.Equal(new[] { "9.9.9.9" }, sim["Sim-Ethernet"].dns4);
        Assert.Null(DnsSwitcher.GetActive());
        Assert.False(DnsSwitcher.BackupExists);
    }

    [Fact]
    public async Task Crash_after_part_of_adapters_is_noticed_and_rolled_back()
    {
        using var sim = new NetSim(new NetSim.State
        {
            adapters = { new NetSim.Adapter(), new NetSim.Adapter { name = "Sim-WiFi", index = 15, guid = "{22222222-2222-2222-2222-222222222222}" } },
        });
        // Успел поменяться только первый адаптер
        await KillDuring(sim, _ => { sim.Edit(s => s.adapters[0].dns4 = Ours.ToList()); return Task.CompletedTask; });
        var active = DnsSwitcher.GetActive()!;
        var perAdapter = sim.Load().adapters.Select(a => (IReadOnlyCollection<IPAddress>)a.dns4.Select(IPAddress.Parse).ToList()).ToList();
        Assert.True(ConnectionMonitor.NeedsRestore(active, sim.CurrentDns(), true, out _, perAdapter));

        var (_, write) = NewLog();
        await DnsSwitcher.RestoreAsync(write);
        Assert.Equal(new[] { "192.168.1.1" }, sim["Sim-Ethernet"].dns4);
        Assert.Equal(new[] { "192.168.1.1" }, sim["Sim-WiFi"].dns4);
        Assert.Null(DnsSwitcher.GetActive());
    }

    [Fact]
    public async Task Crash_after_ipv6_off_without_connection_record_is_found_at_start()
    {
        using var sim = new NetSim(OneEthernet(a => a.dns6 = new() { "fd00::1" }));
        await KillDuring(sim, async script => await sim.RunReal(script));
        Assert.False(sim["Sim-Ethernet"].v6);
        File.Delete(Path.Combine(TestSetup.DataDir, "active.json")); // запись о подключении потеряна

        var state = new StartupState(false, DnsSwitcher.Ipv6LeftOff, DnsSwitcher.BackupExists, false, false, false);
        Assert.Contains(StartupIssue.Ipv6LeftOff, StartupCheck.Inspect(state));

        var (_, write) = NewLog();
        await DnsSwitcher.RestoreAsync(write);
        Assert.True(sim["Sim-Ethernet"].v6);
        Assert.Empty(StartupCheck.Inspect(new StartupState(false, DnsSwitcher.Ipv6LeftOff, DnsSwitcher.BackupExists, false, false, false)));
    }

    [Fact]
    public async Task Ipv6_turned_off_for_connection_is_turned_back_on()
    {
        using var sim = new NetSim(OneEthernet(a => a.dns6 = new() { "fd00::1" }));
        var (log, write) = NewLog();
        await DnsSwitcher.ApplyAsync(Server, new AppSettings(), write);
        Assert.False(sim["Sim-Ethernet"].v6);
        Assert.Contains("{11111111-1111-1111-1111-111111111111}", DnsSwitcher.GetActive()!.Ipv6Disabled);

        await DnsSwitcher.RestoreAsync(write);
        Assert.True(sim["Sim-Ethernet"].v6);
        Assert.Contains(log, l => l.Contains("IPv6 включен обратно"));
    }

    [Fact]
    public async Task Split_without_changing_system_dns_turns_ipv6_back_on()
    {
        // Аудит DNS-15: обычное подключение выключило IPv6, потом «Два DNS» с «Не менять DNS системы» адаптеры не трогает,
        // и выключенный IPv6 больше не нужен до полного отключения
        using var sim = new NetSim(OneEthernet(a => a.dns6 = new() { "fd00::1" }));
        var (log, write) = NewLog();
        await DnsSwitcher.ApplyAsync(Server, new AppSettings(), write);
        Assert.False(sim["Sim-Ethernet"].v6);

        var st = new AppSettings();
        st.SplitDns.Enabled = true; // общего DNS нет: DNS адаптеров не меняется
        await DnsSwitcher.ApplyAsync(Server, st, write);
        Assert.True(sim["Sim-Ethernet"].v6);
        Assert.Empty(DnsSwitcher.GetActive()!.Ipv6Disabled);
        Assert.Contains(log, l => l.Contains("IPv6 включен обратно"));

        await DnsSwitcher.RestoreAsync(write);
        Assert.True(sim["Sim-Ethernet"].v6);
    }

    [Fact]
    public async Task Ipv6_that_would_not_turn_back_on_is_reported_and_retried()
    {
        using var sim = new NetSim(OneEthernet(a => a.dns6 = new() { "fd00::1" }));
        var (log, write) = NewLog();
        await DnsSwitcher.ApplyAsync(Server, new AppSettings(), write);
        Assert.False(sim["Sim-Ethernet"].v6);

        sim.Edit(s => s.adapters[0].failV6On = true);
        await DnsSwitcher.RestoreAsync(write);
        Assert.Equal(new[] { "192.168.1.1" }, sim["Sim-Ethernet"].dns4); // DNS вернулся
        Assert.Equal(new[] { "Sim-Ethernet" }, DnsSwitcher.Ipv6NotRestored);
        Assert.Contains(log, l => l.Contains("IPv6 не включился обратно"));
        Assert.True(File.Exists(Path.Combine(TestSetup.DataDir, "ipv6-disabled.txt"))); // попытка не забыта

        // Драйвер починили: следующее отключение включает IPv6 по файлу, хотя записи о подключении уже нет
        sim.Edit(s => s.adapters[0].failV6On = false);
        await DnsSwitcher.RestoreAsync(write);
        Assert.True(sim["Sim-Ethernet"].v6);
        Assert.Empty(DnsSwitcher.Ipv6NotRestored);
        Assert.False(File.Exists(Path.Combine(TestSetup.DataDir, "ipv6-disabled.txt")));
    }

    [Fact]
    public async Task Ipv6_disabled_by_user_stays_disabled()
    {
        // IPv6 выключил сам пользователь: программа его не включала и не должна включать
        using var sim = new NetSim(OneEthernet(a => { a.v6 = false; a.dns6 = new() { "fd00::1" }; }));
        var (_, write) = NewLog();
        await DnsSwitcher.ApplyAsync(Server, new AppSettings(), write);
        Assert.Empty(DnsSwitcher.GetActive()!.Ipv6Disabled);
        await DnsSwitcher.RestoreAsync(write);
        Assert.False(sim["Sim-Ethernet"].v6);
    }

    [Fact]
    public async Task Split_dns_rules_are_removed_and_foreign_rules_survive()
    {
        var state = OneEthernet();
        state.nrpt.Add(new NetSim.Rule { name = "{corp}", comment = "Corp", ns = { ".corp.example" }, servers = { "10.0.0.1" } });
        using var sim = new NetSim(state);
        var st = new AppSettings();
        st.SplitDns.Enabled = true;
        st.SplitDns.GeneralName = "Общий";
        st.SplitDns.GeneralAddresses = new() { "198.51.100.1" };
        var (_, write) = NewLog();

        await DnsSwitcher.ApplyAsync(Server, st, write);
        var rules = sim.Load().nrpt;
        var ours = Assert.Single(rules, r => r.comment == SplitDns.RuleComment);
        Assert.Contains("chatgpt.com", ours.ns);
        Assert.Equal(Ours, ours.servers);
        Assert.Equal(new[] { "198.51.100.1" }, sim["Sim-Ethernet"].dns4); // на адаптере общий DNS, а не Smart DNS

        await DnsSwitcher.RestoreAsync(write);
        Assert.Equal("Corp", Assert.Single(sim.Load().nrpt).comment);
        Assert.Equal(new[] { "192.168.1.1" }, sim["Sim-Ethernet"].dns4);
    }

    [Fact]
    public async Task Server_name_with_typographic_quote_cannot_add_commands_to_the_script()
    {
        // Имя сервера приходит из источника или импорта: типографская кавычка закрывала строку PowerShell,
        // и следующая команда выполнялась с правами администратора.
        var marker = "chimerion-injection-" + Guid.NewGuid().ToString("N");
        var markerPath = Path.Combine(Path.GetTempPath(), marker);
        var evil = new DnsServer { Name = $"Тест’; New-Item -ItemType File -Force -Path $env:TEMP\\{marker} | Out-Null; ’", Primary = "203.0.113.10", Secondary = "203.0.113.11" };
        using var sim = new NetSim(OneEthernet());
        var st = new AppSettings();
        st.SplitDns.Enabled = true;
        st.SplitDns.GeneralName = "Общий";
        st.SplitDns.GeneralAddresses = new() { "198.51.100.1" };
        var (log, write) = NewLog();
        try
        {
            await DnsSwitcher.ApplyAsync(evil, st, write);
            Assert.False(File.Exists(markerPath), "команда из имени сервера выполнилась");
            Assert.Contains(log, line => line.Contains("Домены ИИ") && line.Contains("Тест’"));
            await DnsSwitcher.RestoreAsync(write);
        }
        finally { File.Delete(markerPath); }
    }

    [Fact]
    public async Task Leftover_rules_are_removed_even_without_connection_record()
    {
        var state = OneEthernet();
        state.nrpt.Add(new NetSim.Rule { name = "{old}", comment = SplitDns.RuleComment, ns = { "claude.ai" }, servers = { "203.0.113.10" } });
        using var sim = new NetSim(state);
        var (_, write) = NewLog();
        await DnsSwitcher.RestoreAsync(write); // active.json нет: например, его удалили вручную
        Assert.Empty(sim.Load().nrpt);
    }

    [Fact]
    public async Task Adapter_switched_during_connection_is_cleaned_on_disconnect()
    {
        // Подключились по кабелю, потом кабель выдернули и включили Wi-Fi. Сторож вернул подключение уже на Wi-Fi.
        // Отключение возвращает кабель по резервной копии (по GUID, хотя он сейчас не активен), а Wi-Fi, которого
        // в копии нет, сбрасывает на автоматические DNS, потому что на нем стоят адреса CHIMERION
        var wifi = new NetSim.Adapter { name = "Sim-WiFi", index = 15, guid = "{22222222-2222-2222-2222-222222222222}", status = "Disconnected", dhcp4 = new() { "10.0.0.1" }, dns4 = new() { "10.0.0.1" } };
        using var sim = new NetSim(new NetSim.State { adapters = { new NetSim.Adapter(), wifi } });
        var (_, write) = NewLog();
        await DnsSwitcher.ApplyAsync(Server, new AppSettings(), write);

        sim.Edit(s => { s.adapters[0].status = "Disconnected"; s.adapters[1].status = "Up"; });
        var active = DnsSwitcher.GetActive()!;
        Assert.True(ConnectionMonitor.NeedsRestore(active, sim.CurrentDns(), rulesPresent: true, out _));
        await DnsSwitcher.ApplyAsync(Server, new AppSettings(), write);
        Assert.Equal(Ours, sim["Sim-WiFi"].dns4);

        await DnsSwitcher.RestoreAsync(write);
        Assert.Equal(new[] { "192.168.1.1" }, sim["Sim-Ethernet"].dns4);
        Assert.Equal(new[] { "10.0.0.1" }, sim["Sim-WiFi"].dns4);
    }

    [Fact]
    public async Task Dns_reset_by_another_program_is_detected_and_restored()
    {
        using var sim = new NetSim(OneEthernet());
        var (_, write) = NewLog();
        await DnsSwitcher.ApplyAsync(Server, new AppSettings(), write);
        var active = DnsSwitcher.GetActive()!;
        Assert.False(ConnectionMonitor.NeedsRestore(active, sim.CurrentDns(), true, out _));

        // Другая программа (VPN-клиент, «оптимизатор») поставила свой DNS
        sim.Edit(s => s.adapters[0].dns4 = new() { "8.8.8.8" });
        Assert.True(ConnectionMonitor.NeedsRestore(active, sim.CurrentDns(), true, out _));
        await DnsSwitcher.ApplyAsync(Server, new AppSettings(), write);
        Assert.Equal(Ours, sim["Sim-Ethernet"].dns4);

        // При отключении возвращается то, что было до подключения, а не DNS чужой программы
        await DnsSwitcher.RestoreAsync(write);
        Assert.Equal(new[] { "192.168.1.1" }, sim["Sim-Ethernet"].dns4);
    }

    [Fact]
    public async Task After_reboot_connection_record_survives_and_reset_is_noticed()
    {
        using var sim = new NetSim(OneEthernet());
        var (_, write) = NewLog();
        await DnsSwitcher.ApplyAsync(Server, new AppSettings(), write);

        // «Перезагрузка»: в памяти ничего не осталось, есть только файлы. Обновление Windows сбросило DNS на DHCP
        var record = JsonSerializer.Deserialize<DnsSwitcher.ActiveConnection>(
            File.ReadAllText(Path.Combine(TestSetup.DataDir, "active.json")), Storage.Options)!;
        Assert.Equal(Server.Id, record.ServerId);
        Assert.False(ConnectionMonitor.NeedsRestore(record, sim.CurrentDns(), true, out _));
        sim.Edit(s => s.adapters[0].dns4 = new() { "192.168.1.1" });
        Assert.True(ConnectionMonitor.NeedsRestore(record, sim.CurrentDns(), true, out _));

        await DnsSwitcher.ApplyAsync(Server, new AppSettings(), write);
        Assert.Equal(Ours, sim["Sim-Ethernet"].dns4);
        await DnsSwitcher.RestoreAsync(write);
    }

    [Fact]
    public async Task Disconnect_that_leaves_our_dns_keeps_the_record_for_retry()
    {
        using var sim = new NetSim(OneEthernet());
        var (log, write) = NewLog();
        await DnsSwitcher.ApplyAsync(Server, new AppSettings(), write);

        sim.Edit(s => s.adapters[0].failSet = true);
        await Assert.ThrowsAsync<InvalidOperationException>(() => DnsSwitcher.RestoreAsync(write));
        Assert.Contains(log, l => l.Contains("Остались адреса CHIMERION"));
        Assert.NotNull(DnsSwitcher.GetActive()); // запись не потеряна: отключиться можно снова

        sim.Edit(s => s.adapters[0].failSet = false);
        await DnsSwitcher.RestoreAsync(write);
        Assert.Equal(new[] { "192.168.1.1" }, sim["Sim-Ethernet"].dns4);
        Assert.Null(DnsSwitcher.GetActive());
    }

    private static string RepoFile(string name)
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, name)) && File.Exists(Path.Combine(d.FullName, "CHIMERION.csproj"))) return Path.Combine(d.FullName, name);
        throw new FileNotFoundException(name);
    }

    [Fact]
    public async Task Emergency_reset_script_restores_dns_ipv6_and_rules_after_crash()
    {
        // Программа упала после подключения в «Двух DNS» с выключенным IPv6, и до записи об IPv6 в active.json
        // дело не дошло. reset-dns.cmd из архива должен вернуть все: DNS, IPv6 и правила NRPT
        using var sim = new NetSim(OneEthernet(a => a.dns6 = new() { "fd00::1" }));
        var st = new AppSettings();
        st.SplitDns.Enabled = true;
        st.SplitDns.GeneralAddresses = new() { "198.51.100.1" };
        var (_, write) = NewLog();
        await DnsSwitcher.ApplyAsync(Server, st, write);
        Assert.False(sim["Sim-Ethernet"].v6);
        Assert.NotEmpty(sim.Load().nrpt);

        var appData = Path.Combine(Path.GetTempPath(), $"chimerion-reset-{Guid.NewGuid():N}");
        var dnex = Directory.CreateDirectory(Path.Combine(appData, "DNEX")).FullName;
        foreach (var f in new[] { "active.json", "dns-backup.json", "ipv6-disabled.txt" })
            File.Copy(Path.Combine(TestSetup.DataDir, f), Path.Combine(dnex, f));
        var active = File.ReadAllText(Path.Combine(dnex, "active.json"));
        File.WriteAllText(Path.Combine(dnex, "active.json"), System.Text.RegularExpressions.Regex.Replace(active, @"""ipv6Disabled"": \[[^\]]*\]", @"""ipv6Disabled"": []"));
        try
        {
            var script = $"$env:APPDATA = '{appData.Replace("'", "''")}'\n" + File.ReadAllText(RepoFile("reset-dns.ps1"));
            var (code, output) = await sim.RunReal(script);
            Assert.True(code == 0, $"код {code}: {output}");
            Assert.Equal(new[] { "192.168.1.1" }, sim["Sim-Ethernet"].dns4);
            Assert.True(sim["Sim-Ethernet"].v6, output);
            Assert.DoesNotContain(sim.Load().nrpt, r => r.comment == SplitDns.RuleComment);
            Assert.Contains("Готово", output);
        }
        finally { Directory.Delete(appData, true); }
    }

    [Fact]
    public async Task Declined_admin_prompt_keeps_previous_connection()
    {
        using var sim = new NetSim(OneEthernet());
        var (_, write) = NewLog();
        await DnsSwitcher.ApplyAsync(Server, new AppSettings(), write);
        var other = new DnsServer { Name = "Другой", Primary = "198.51.100.20" };

        sim.Before = script => script.Contains("$ifs =") ? throw new OperationCanceledException("Запрос прав администратора отклонен") : Task.CompletedTask;
        await Assert.ThrowsAsync<OperationCanceledException>(() => DnsSwitcher.ApplyAsync(other, new AppSettings(), write));

        Assert.Equal(Server.Id, DnsSwitcher.GetActive()!.ServerId);
        Assert.Equal(Ours, sim["Sim-Ethernet"].dns4);
        Assert.DoesNotContain(sim.Scripts, s => s.Contains("-ResetServerAddresses")); // отката не было: DNS не менялся
        sim.Before = null;
        await DnsSwitcher.RestoreAsync(write);
    }
}
