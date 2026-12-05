using Dnex.Services.Tools;
using Xunit;

namespace Dnex.Tests;

/// <summary>
/// Обращение 9 (04.12.2026): антивирус удалил winws.exe сразу после распаковки, а программа писала «zapret не
/// установлен» и при каждом нажатии качала zapret заново. Теперь видно, что файлы удалил антивирус.
/// </summary>
[Collection("scenarios")]
public class ZapretAntivirusTests
{
    private static string TempBin(params string[] files)
    {
        var dir = Path.Combine(Path.GetTempPath(), "chimerion-test-" + Guid.NewGuid().ToString("N"), "bin");
        Directory.CreateDirectory(dir);
        foreach (var f in files) File.WriteAllText(Path.Combine(dir, f), "x");
        return dir;
    }

    [Fact]
    public void Full_set_has_nothing_missing()
    {
        var bin = TempBin("winws.exe", "WinDivert.dll", "WinDivert64.sys", "cygwin1.dll");
        try { Assert.Empty(ZapretTool.MissingCore(bin)); }
        finally { Directory.Delete(Path.GetDirectoryName(bin)!, true); }
    }

    [Fact]
    public void Files_removed_by_antivirus_are_named()
    {
        var bin = TempBin("WinDivert.dll", "cygwin1.dll"); // остались только «безобидные» файлы
        try { Assert.Equal(new[] { "winws.exe", "WinDivert64.sys" }, ZapretTool.MissingCore(bin)); }
        finally { Directory.Delete(Path.GetDirectoryName(bin)!, true); }
    }

    [Fact]
    public void Message_says_antivirus_and_names_the_folder()
    {
        var text = ZapretTool.AntivirusRemoved(new[] { "winws.exe" });
        Assert.Contains("Антивирус удалил файлы zapret (winws.exe)", text);
        Assert.Contains(ZapretTool.Dir, text);
        Assert.Contains("исключения антивируса", text);
    }

    [Fact]
    public void Message_is_translated_in_english_mode()
    {
        var text = ZapretTool.AntivirusRemoved(new[] { "winws.exe", "WinDivert64.sys" });
        var p = typeof(Dnex.Services.Loc).GetProperty("Lang")!;
        p.SetValue(null, "en");
        string en;
        try { en = Dnex.Services.Loc.T(text); }
        finally { p.SetValue(null, "ru"); }
        Assert.StartsWith("The antivirus removed the zapret files (winws.exe, WinDivert64.sys)", en);
        Assert.Contains(ZapretTool.Dir, en);
    }
}
