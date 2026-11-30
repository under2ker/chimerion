using System.IO;
using Dnex.Models;
using Dnex.Services;
using Xunit;

namespace Dnex.Tests;

/// <summary>
/// Аудит DNS-04: active.json или dns-backup.json заняты другой программой (антивирус, резервное копирование).
/// По «пустому» чтению занятого файла сеть меняться не должна.
/// </summary>
[Collection("scenarios")]
public class DnsStateBusyTests : IDisposable
{
    private static readonly DnsServer Main = new() { Name = "Основной", Primary = "203.0.113.10", Secondary = "203.0.113.11" };
    private readonly TimeSpan _read = Storage.ReadWait;

    public DnsStateBusyTests() => Storage.ReadWait = TimeSpan.FromMilliseconds(300);
    public void Dispose() => Storage.ReadWait = _read;

    private static NetSim.State OneEthernet() => new() { adapters = { new NetSim.Adapter() } };

    private static FileStream Lock(string file) =>
        new(Storage.PathOf(file), FileMode.Open, FileAccess.ReadWrite, FileShare.None);

    [Fact]
    public async Task Busy_backup_disconnect_changes_nothing_and_works_after_release()
    {
        using var sim = new NetSim(OneEthernet());
        await DnsSwitcher.ApplyAsync(Main, new AppSettings(), _ => { });
        Assert.Equal(new[] { "203.0.113.10", "203.0.113.11" }, sim["Sim-Ethernet"].dns4);

        using (Lock("dns-backup.json"))
            await Assert.ThrowsAsync<StateFileBusyException>(() => DnsSwitcher.RestoreAsync(_ => { }));
        // Сеть и файлы те же: DNS не сброшен на автоматический, копия и запись о подключении на месте
        Assert.Equal(new[] { "203.0.113.10", "203.0.113.11" }, sim["Sim-Ethernet"].dns4);
        Assert.True(DnsSwitcher.BackupExists);
        Assert.NotNull(DnsSwitcher.GetActive());

        await DnsSwitcher.RestoreAsync(_ => { });
        Assert.Equal(new[] { "192.168.1.1" }, sim["Sim-Ethernet"].dns4);
        Assert.False(DnsSwitcher.BackupExists);
    }

    [Fact]
    public async Task Busy_active_file_at_startup_is_treated_as_connected_and_backup_kept()
    {
        using var sim = new NetSim(OneEthernet());
        await DnsSwitcher.ApplyAsync(Main, new AppSettings(), _ => { });
        var path = Storage.PathOf("active.json");
        File.SetLastWriteTimeUtc(path, File.GetLastWriteTimeUtc(path).AddSeconds(5)); // кэш записи устарел, файл перечитывается

        using (Lock("active.json"))
        {
            Assert.Null(DnsSwitcher.GetActive());
            Assert.True(DnsSwitcher.ActiveUnread);
            var state = StartupCheck.Current(Array.Empty<Dnex.Services.Tools.Tool>());
            Assert.True(state.Connected);
            Assert.DoesNotContain(StartupIssue.StaleBackup, StartupCheck.Inspect(state));
            await Assert.ThrowsAsync<StateFileBusyException>(() => DnsSwitcher.RestoreAsync(_ => { }));
        }
        Assert.Equal(new[] { "203.0.113.10", "203.0.113.11" }, sim["Sim-Ethernet"].dns4);
        Assert.True(DnsSwitcher.BackupExists);

        Assert.NotNull(DnsSwitcher.GetActive());
        Assert.False(DnsSwitcher.ActiveUnread);
        await DnsSwitcher.RestoreAsync(_ => { });
        Assert.Equal(new[] { "192.168.1.1" }, sim["Sim-Ethernet"].dns4);
    }
}
