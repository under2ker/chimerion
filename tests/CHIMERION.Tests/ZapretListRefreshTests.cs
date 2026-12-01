using Dnex.Services;
using Dnex.Services.Tools;
using Xunit;

namespace Dnex.Tests;

/// <summary>Большие списки zapret: обход не ждет их скачивания, свежие докачиваются в фоне (аудит T-10, T-09).</summary>
[Collection("scenarios")]
public class ZapretListRefreshTests
{
    private static string ListPath(RemoteList l) => Path.Combine(Storage.Dir, "lists", l.Id + ".lst");

    [Fact]
    public void Only_an_existing_old_copy_is_stale()
    {
        var l = RemoteLists.Get("refilter-domains")!;
        var path = ListPath(l);
        var old = File.Exists(path) ? File.ReadAllBytes(path) : null;
        try
        {
            if (File.Exists(path)) File.Delete(path);
            Assert.False(RemoteLists.IsStale(l)); // копии нет: ее качают сразу, а не в фоне
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "example.com\n");
            Assert.False(RemoteLists.IsStale(l));
            File.SetLastWriteTime(path, DateTime.Now - l.Refresh - TimeSpan.FromMinutes(1));
            Assert.True(RemoteLists.IsStale(l));
        }
        finally { if (old == null) File.Delete(path); else File.WriteAllBytes(path, old); }
    }

    [Fact]
    public async Task No_restart_when_lists_did_not_change_or_bypass_is_off()
    {
        var l = RemoteLists.Get("refilter-domains")!;
        var path = ListPath(l);
        var old = File.Exists(path) ? File.ReadAllBytes(path) : null;
        var ensure = ZapretTool.EnsureList;
        var notices = new List<string>();
        ZapretTool.ListNotice = notices.Add;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "example.com\n");
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-2));
            var z = new ZapretTool();

            // Сеть недоступна: копия прежняя, перезапуска нет
            ZapretTool.EnsureList = _ => Task.CompletedTask;
            Assert.False(await z.RefreshListsCoreAsync(new() { l }));

            // Копия обновилась, но обход не запущен: тоже без перезапуска и без сообщений
            ZapretTool.EnsureList = _ => { File.WriteAllText(path, "example.org\n"); return Task.CompletedTask; };
            Assert.False(await z.RefreshListsCoreAsync(new() { l }));
            Assert.Empty(notices);
        }
        finally
        {
            ZapretTool.EnsureList = ensure;
            ZapretTool.ListNotice = null;
            if (old == null) File.Delete(path); else File.WriteAllBytes(path, old);
        }
    }

    [Fact]
    public void Network_count_is_recounted_only_after_the_file_changes()
    {
        var ipset = Path.Combine(ZapretTool.Dir, "lists", "ipset-all.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(ipset)!);
        var old = File.Exists(ipset) ? File.ReadAllText(ipset) : null;
        try
        {
            var z = new ZapretTool();
            z.State.IpSet = true;
            File.WriteAllText(ipset, "1.2.3.0/24\r\n5.6.7.0/24\r\n");
            Assert.Equal(2, z.Coverage(null).Networks);
            File.WriteAllText(ipset, "1.2.3.0/24\r\n5.6.7.0/24\r\n9.9.9.0/24\r\n");
            File.SetLastWriteTimeUtc(ipset, DateTime.UtcNow.AddMinutes(1));
            Assert.Equal(3, z.Coverage(null).Networks);
        }
        finally { if (old == null) File.Delete(ipset); else File.WriteAllText(ipset, old); }
    }
}
