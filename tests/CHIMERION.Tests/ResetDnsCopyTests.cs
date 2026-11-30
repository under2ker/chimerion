using System.IO;
using Dnex.Services;
using Xunit;

namespace Dnex.Tests;

/// <summary>Аудит DNS-14: копия reset-dns в папке данных переживает удаление папки программы.</summary>
public class ResetDnsCopyTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "chimerion-resetcopy-" + Guid.NewGuid().ToString("N"));
    private string App => Path.Combine(_root, "app");
    private string Data => Path.Combine(_root, "data");

    public ResetDnsCopyTests() => Directory.CreateDirectory(App);
    public void Dispose() { try { Directory.Delete(_root, true); } catch (IOException) { } }

    private void Put(string name, string text) => File.WriteAllText(Path.Combine(App, name), text);

    [Fact]
    public void Copies_both_files_and_refreshes_changed_ones()
    {
        Put("reset-dns.cmd", "cmd v1"); Put("reset-dns.ps1", "ps v1");
        Assert.True(ResetDnsCopy.Ensure(App, Data));
        Assert.Equal("cmd v1", File.ReadAllText(Path.Combine(Data, "reset-dns.cmd")));
        Assert.Equal("ps v1", File.ReadAllText(Path.Combine(Data, "reset-dns.ps1")));

        Put("reset-dns.ps1", "ps v2"); // новая версия программы
        Assert.True(ResetDnsCopy.Ensure(App, Data));
        Assert.Equal("ps v2", File.ReadAllText(Path.Combine(Data, "reset-dns.ps1")));
    }

    [Fact]
    public void Does_nothing_without_both_files()
    {
        Put("reset-dns.cmd", "cmd only");
        Assert.False(ResetDnsCopy.Ensure(App, Data));
        Assert.False(Directory.Exists(Data));
    }

    [Fact]
    public void Same_folder_is_left_alone()
    {
        Put("reset-dns.cmd", "a"); Put("reset-dns.ps1", "b");
        Assert.True(ResetDnsCopy.Ensure(App, App));
        Assert.Equal("a", File.ReadAllText(Path.Combine(App, "reset-dns.cmd")));
    }
}
